using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.MechArena
{
    public class MechArenaForm : TxForm
    {
        private static readonly Size DesignSize = new Size(420, 570);
        private static MechArenaForm _instance;
        public static MechArenaForm Instance => _instance ?? (_instance = new MechArenaForm());

        private readonly WebView2 _web = new WebView2 { Dock = DockStyle.Fill, Visible = false };
        private readonly Label _loading = new Label
        {
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Text = "正在加载机器人大作战…"
        };
        private readonly Timer _tick = new Timer { Interval = 16 };
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly MechArenaViewportInput _input = new MechArenaViewportInput();
        private MechArenaEngine _engine;
        private TxDocument _study;
        private TxDocumentCollection _documents;
        private bool _dpiApplied;
        private bool _ready;
        private bool _capturePending;
        private bool _tour;
        private long _lastTick;
        private long _lastHud;
        private long _restartAt;
        private long _accumulated;
        private string _mode = "idle";
        private string _error;

        public MechArenaForm()
        {
            FormUiKit.InitStandardForm(this, "机器人大作战", DesignSize, new Size(350, 440), sizable: true);
            TrySetSemiModal();
            Controls.Add(_web);
            Controls.Add(_loading);
            _tick.Tick += OnTick;
            TxGraphicViewer.MouseDown += OnViewportDown;
            TxGraphicViewer.MouseMove += OnViewportMove;
            TxGraphicViewer.MouseUp += OnViewportButton;
            TxGraphicViewer.MouseDoubleClick += OnViewportButton;
        }

        private void TrySetSemiModal()
        {
            try { SemiModal = false; } catch { }
        }

        internal void OpenMode(bool tour)
        {
            SelectMode(tour);
            if (!Visible) Show();
            BringToFront();
            Focus();
            if (_tour && _engine == null) StartGame();
        }

        private void SelectMode(bool tour)
        {
            if (_tour == tour) return;
            StopGame();
            _tour = tour;
            Text = tour ? "产线游览" : "机器人大作战";
            _loading.Text = "正在加载" + Text + "…";
            PublishHud();
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _dpiApplied, DesignSize);
            try
            {
                var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TxTools", "WebView2", "MechArena");
                var environment = await CoreWebView2Environment.CreateAsync(null, cache);
                if (IsDisposed || Disposing) return;
                await _web.EnsureCoreWebView2Async(environment);
                if (IsDisposed || Disposing) return;
                _web.AllowExternalDrop = false;
                var core = _web.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.NewWindowRequested += (sender, args) => args.Handled = true;
                bool allowDocument = true;
                core.NavigationStarting += (sender, args) =>
                {
                    if (args.Uri == "about:blank") return;
                    args.Cancel = !allowDocument || !args.Uri.StartsWith("data:text/html;", StringComparison.Ordinal);
                    if (!args.Cancel) allowDocument = false;
                };
                core.NavigationCompleted += (sender, args) =>
                {
                    if (!args.IsSuccess && !_ready) _loading.Text = "界面加载失败 · " + args.WebErrorStatus;
                };
                core.WebMessageReceived += OnWebMessage;
                using (var stream = typeof(MechArenaForm).Assembly.GetManifestResourceStream("TxTools.MechArena.Arena.html"))
                using (var reader = new StreamReader(stream))
                    core.NavigateToString(PluginUiPolicy.PrepareWebDocument(reader.ReadToEnd()));
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing) _loading.Text = "无法打开界面 · " + ex.Message;
            }
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            switch (e.TryGetWebMessageAsString())
            {
                case "ready":
                    _ready = true;
                    _loading.Visible = false;
                    _web.Visible = true;
                    PublishHud();
                    break;
                case "start":
                    if (_ready && (_engine == null || _mode == "victory" || _mode == "defeat")) StartGame();
                    break;
                case "stop":
                    StopGame();
                    PublishHud();
                    break;
                case "switch":
                    if (!_ready) break;
                    SelectMode(!_tour);
                    if (_tour) StartGame();
                    break;
            }
        }

        private void StartGame()
        {
            StopGame();
            try
            {
                _engine = new MechArenaEngine();
                _engine.Initialize(_tour);
                _study = TxApplication.ActiveDocument;
                _study.Unloading += OnStudyUnloading;
                _documents = TxApplication.DocumentCollection;
                _documents.StudyModeChanging += OnStudyModeChanging;
                _mode = "ready";
                _lastTick = _clock.ElapsedMilliseconds;
                _tick.Start();
                PublishHud();
            }
            catch (Exception ex)
            {
                Fail("初始化失败", ex);
            }
        }

        private void StopGame(bool beforeModeChange = false)
        {
            _tick.Stop();
            _input.Release();
            if (_study != null)
            {
                _study.Unloading -= OnStudyUnloading;
                _study = null;
            }
            if (_documents != null)
            {
                _documents.StudyModeChanging -= OnStudyModeChanging;
                _documents = null;
            }
            var engine = _engine;
            _engine = null;
            _restartAt = 0;
            _accumulated = 0;
            _mode = "idle";
            _error = null;
            engine?.Dispose(beforeModeChange);
        }

        private void Fail(string operation, Exception ex)
        {
            StopGame();
            _mode = "error";
            _error = operation + " · " + ex.Message;
            PublishHud();
        }

        private void OnViewportDown(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (InvokeRequired || _engine == null ||
                (_mode != "ready" && _mode != "live" && _mode != "paused")) return;
            if (_input.BlocksViewerMouse)
            {
                if (e.Button == MouseButtons.Left) _input.PressFire();
                e.Handled = true;
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            if (_capturePending) return;
            e.Handled = true;
            try
            {
                var engine = _engine;
                _input.Reserve(new Point(e.X, e.Y));
                _capturePending = true;
                // Finish this native message before moving the pointer or changing the camera.
                BeginInvoke((Action)(() => CaptureViewport(engine)));
            }
            catch (Exception ex)
            {
                _capturePending = false;
                _input.Release();
                _error = ex.Message;
                PublishHud();
            }
        }

        private void CaptureViewport(MechArenaEngine engine)
        {
            _capturePending = false;
            if (IsDisposed || Disposing || _engine != engine) return;
            try
            {
                if (!engine.IsCurrentStudy)
                {
                    _input.Release();
                    return;
                }
                var activeViewer = TxApplication.ViewersManager.GetActiveViewer() as TxGraphicViewer;
                if (activeViewer != null && activeViewer.InstanceIndex != engine.Viewer.InstanceIndex)
                {
                    _input.Release();
                    _error = "请点击主 3D 视口。";
                    PublishHud();
                    return;
                }
                engine.UsePerspective();
                engine.UpdateCamera();
                TxApplication.RefreshDisplay();
                var aim = AimPixel();
                if (!_input.TryGetCenter(aim, out var screenAim))
                    throw new InvalidOperationException("无法定位主 3D 视口中心。");
                MovePanelOffAim(screenAim);
                if (!_input.Capture(aim, showReticle: !engine.IsTour))
                    throw new InvalidOperationException("请先激活 Process Simulate，并确认主 3D 视口中心未被遮挡。");
                _mode = "live";
                _error = null;
                _lastTick = _clock.ElapsedMilliseconds;
                PublishHud();
            }
            catch (Exception ex)
            {
                _input.Release();
                _error = ex.Message;
                PublishHud();
            }
        }

        private void MovePanelOffAim(Point center)
        {
            if (!Bounds.Contains(center)) return;
            var area = Screen.FromPoint(center).WorkingArea;
            int x = center.X - area.Left > area.Right - center.X ? area.Left : area.Right - Width;
            Location = new Point(x, Math.Max(area.Top, Math.Min(Top, area.Bottom - Height)));
        }

        private void OnViewportButton(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (!_input.BlocksViewerMouse) return;
            if (e.Button == MouseButtons.Left && !MechArenaViewportInput.IsDown(Keys.LButton)) _input.ReleaseFire();
            e.Handled = true;
        }

        private void OnViewportMove(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (_input.BlocksViewerMouse) e.Handled = true;
        }

        private void OnStudyUnloading(object sender, TxDocument_UnloadingEventArgs e)
        {
            StopGame();
            _error = _tour ? "工程已关闭，游览已结束。" : "工程已关闭，本局已结束。";
            PublishHud();
        }

        private void OnStudyModeChanging(object sender, TxDocumentCollection_StudyModeChangingEventArgs e)
        {
            StopGame(beforeModeChange: true);
            _error = _tour ? "工程模式正在切换，游览已结束。" : "工程模式正在切换，本局已结束。";
            PublishHud();
        }

        private Point AimPixel()
        {
            var projected = _engine.Viewer.PointScreenCoordinates(_engine.AimPoint);
            return new Point((int)Math.Round(projected.X), (int)Math.Round(projected.Y));
        }

        private void OnTick(object sender, EventArgs e)
        {
            long now = _clock.ElapsedMilliseconds;
            long elapsed = now - _lastTick;
            _lastTick = now;

            try
            {
                if (!_engine.IsCurrentStudy)
                {
                    StopGame();
                    _error = _tour ? "工程已切换，游览已结束。" : "工程已切换，本局已结束。";
                    PublishHud();
                    return;
                }

                if (_restartAt != 0 && now >= _restartAt)
                {
                    StartGame();
                    return;
                }

                if (_input.Captured)
                {
                    var inputState = _input.Sample(AimPixel(), out int dx, out int dy);
                    if (inputState == ViewportSample.Active)
                        PlayFrame(Math.Min(elapsed, 100), dx, dy, now);
                    else
                    {
                        _input.Release();
                        _accumulated = 0;
                        _mode = "paused";
                        _error = inputState == ViewportSample.LostFocus
                            ? "Process Simulate 已退到后台或视口已关闭。点击主 3D 视口继续。" : null;
                        PublishHud();
                    }
                }

                if (!_tour && now - _lastHud >= 100 && (_mode == "live" || _mode == "defeat")) PublishHud();
            }
            catch (Exception ex)
            {
                Fail(_tour ? "游览已停止" : "游戏已停止", ex);
            }
        }

        private void PlayFrame(long elapsed, int dx, int dy, long now)
        {
            bool turned = dx != 0 || dy != 0;
            if (turned) _engine.Turn(dx, dy);
            var previousPosition = _engine.Player.Position;
            bool advanced = false;
            _accumulated += elapsed;
            while (_accumulated >= MechArenaEngine.StepMilliseconds && !_engine.GameOver && !_engine.Victory)
            {
                _accumulated -= MechArenaEngine.StepMilliseconds;
                _engine.Update(MechArenaViewportInput.IsDown(Keys.W), MechArenaViewportInput.IsDown(Keys.S),
                    MechArenaViewportInput.IsDown(Keys.A), MechArenaViewportInput.IsDown(Keys.D),
                    !_engine.IsTour && _input.ReadFire());
                advanced = true;
            }
            bool cameraChanged = turned || !ReferenceEquals(previousPosition, _engine.Player.Position);
            if (cameraChanged)
                _engine.UpdateCamera();
            if (_engine.IsTour)
            {
                if (cameraChanged) _engine.Viewer.Refresh();
                return;
            }
            if (cameraChanged || advanced)
                TxApplication.RefreshDisplay();
            if (!_engine.GameOver && !_engine.Victory) return;

            _input.Release();
            _mode = _engine.GameOver ? "defeat" : "victory";
            if (_engine.GameOver) _restartAt = now + 3000;
            PublishHud();
        }

        private void PublishHud()
        {
            if (!_ready || IsDisposed || Disposing) return;
            _lastHud = _clock.ElapsedMilliseconds;
            var engine = _engine;
            _web.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(new
            {
                tour = _tour,
                mode = _mode,
                error = _error,
                health = engine?.Player.Health,
                score = engine?.Score ?? 0,
                time = engine?.Time ?? 0,
                shots = engine?.ProjectileCount ?? 0,
                restart = _restartAt == 0 ? 0 : Math.Max(0, (int)Math.Ceiling((_restartAt - _lastHud) / 1000.0)),
                enemies = engine?.Enemies.Select(enemy =>
                {
                    bool boss = engine.Boss.Active && engine.Boss.Members.Contains(enemy);
                    return new { name = enemy.RobotName, health = enemy.Health,
                        max = boss ? MechArenaEngine.BOSS_MEMBER_HP : MechArenaEngine.ENEMY_MAX_HP, boss };
                }).ToArray()
            }));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                TxGraphicViewer.MouseDown -= OnViewportDown;
                TxGraphicViewer.MouseMove -= OnViewportMove;
                TxGraphicViewer.MouseUp -= OnViewportButton;
                TxGraphicViewer.MouseDoubleClick -= OnViewportButton;
                try { StopGame(); } catch { }
                _tick.Dispose();
                _input.Dispose();
                if (_instance == this) _instance = null;
            }
            base.Dispose(disposing);
        }
    }
}
