using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.TxRender
{
    internal sealed partial class RenderPanel
    {
        private PhotoWindow photo;

        private void StartPhoto(string json)
        {
            try
            {
                if (photo != null && !photo.IsDisposed && photo.Rendering)
                {
                    photo.Activate();
                    return;
                }
                var settings = JsonConvert.DeserializeObject<PhotoSettings>(json);
                settings.Validate();
                if (current == null || settings.Frame != current.Number)
                    throw new InvalidOperationException("同步帧已更新，请暂停同步后再渲染。");
                scene.CheckDocument();
                if (current.Scope != scope) throw new InvalidOperationException("正在更新可见范围，请稍后渲染。");
                var hidden = new HashSet<int>(current.Scope.HiddenIndices());
                // Detach the render from the PS document. Pose arrays and pairs are immutable per frame.
                var meshes = scene.Meshes.ToArray();
                var poses = displayed;
                var pairs = current.Pairs;
                var pair = settings.Pair < 0 ? null : pairs[settings.Pair];
                photo = new PhotoWindow(settings, token =>
                {
                    HashSet<int> visible = null;
                    if (settings.Isolated)
                        visible = pair?.Faces ?? new HashSet<int>(pairs.SelectMany(p => p.Faces));
                    var tree = new SurfaceMesh.RayTree(meshes, poses, pair, visible, token, hidden);
                    return new PhotoRenderer(tree,settings);
                });
                photo.Show();
            }
            catch (Exception ex) { Send(new { type = "notice", text = "无法启动照片渲染。"+ex.Message }); }
        }
    }

    internal sealed class PhotoWindow : TxForm
    {
        private readonly Size design = new Size(1020,720);
        private readonly PhotoSettings settings;
        private Func<CancellationToken,PhotoRenderer> create;
        private readonly PictureBox preview = new PictureBox { Dock = DockStyle.Fill, BackColor = Color.FromArgb(19,28,39),
            SizeMode = PictureBoxSizeMode.Zoom };
        private readonly Label status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true, Text = "正在准备原始网格…" };
        private readonly ProgressBar bar = new ProgressBar { Dock = DockStyle.Bottom, Height = 6 };
        private readonly Button save = FormUiKit.MkBtn("保存 PNG",FormUiKit.Theme.BtnPrimary,112,32);
        private readonly Button cancel = FormUiKit.MkBtn("取消渲染",FormUiKit.Theme.BtnSecondary,112,32);
        private readonly CancellationTokenSource job = new CancellationTokenSource();
        private bool scaled;
        internal bool Rendering { get; private set; } = true;

        internal PhotoWindow(PhotoSettings settings, Func<CancellationToken,PhotoRenderer> create)
        {
            this.settings = settings;
            this.create = create;
            SemiModal = false;
            FormUiKit.InitStandardForm(this,"TxRender · 照片渲染",design,new Size(600,410),sizable:true);
            var footer = new TableLayoutPanel { Dock = DockStyle.Bottom, ColumnCount = 3, RowCount = 1,
                Padding = new Padding(12,8,8,8), AutoSize = true };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.Controls.Add(status,0,0);
            footer.Controls.Add(cancel,1,0);
            footer.Controls.Add(save,2,0);
            Controls.Add(preview);
            Controls.Add(bar);
            Controls.Add(footer);
            save.Enabled = false;
            save.Click += (s,e) => SavePhoto();
            cancel.Click += (s,e) => Close();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this,ref scaled,design);
            MaximizeBox = true;
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            var token = job.Token;
            var resolution = settings.Resolution(settings.Size);
            string description = $"{resolution.Width} × {resolution.Height}  ·  {settings.Samples} 次采样  ·  帧 {settings.Frame}";
            IProgress<int> progress = new Progress<int>(percent =>
            {
                if (!Rendering || IsDisposed || token.IsCancellationRequested || percent < bar.Value) return;
                bar.Value = percent;
                status.Text = $"正在渲染 {percent}%   ·   {description}";
            });
            try
            {
                var factory = create;
                create = null;
                var renderer = await Task.Run(() => factory(token),token);
                token.ThrowIfCancellationRequested();
                status.Text = "生成预览   ·   " + description;
                SetImage(await Task.Run(() => renderer.Render(420,1,token,null),token));
                token.ThrowIfCancellationRequested();
                progress.Report(0);
                SetImage(await Task.Run(() => renderer.Render(settings.Size,settings.Samples,token,progress.Report),token));
                token.ThrowIfCancellationRequested();
                status.Text = "渲染完成   ·   " + description;
                bar.Value = 100;
                save.Enabled = true;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!IsDisposed) status.Text = "渲染失败。"+ex.Message;
            }
            finally
            {
                Rendering = false;
                if (!IsDisposed) cancel.Text = "关闭";
                job.Dispose();
            }
        }

        private void SetImage(Bitmap image)
        {
            if (IsDisposed || Disposing) { image.Dispose(); return; }
            var old = preview.Image;
            preview.Image = image;
            old?.Dispose();
        }

        private void SavePhoto()
        {
            using var dialog = new SaveFileDialog { Filter = "PNG 图片 (*.png)|*.png", DefaultExt = "png",
                FileName = $"TxRender_{DateTime.Now:yyyyMMdd_HHmmss}.png", OverwritePrompt = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                preview.Image.Save(dialog.FileName,ImageFormat.Png);
                status.Text = "已保存到 " + dialog.FileName;
            }
            catch (Exception ex) { MessageBox.Show(this,ex.Message,"保存图片失败"); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            {
                if (Rendering) job.Cancel();
                preview.Image?.Dispose();
                preview.Image = null;
            }
            base.Dispose(disposing);
        }
    }
}
