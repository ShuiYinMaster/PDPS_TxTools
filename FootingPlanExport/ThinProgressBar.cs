using System;
using System.Drawing;
using System.Windows.Forms;

namespace TxTools.FootingPlanExport
{
    // 原生 ProgressBar 受系统主题最小高度限制，缩到 8 px 仍显得粗。
    // 这里自绘一条细进度条：底色 + 填充 + 1 px 边框，不依赖 PS 程序集，便于单独回归。
    internal sealed class ThinProgressBar : Control
    {
        private int _value;
        private Color _fillColor = Color.FromArgb(0, 190, 215);

        internal ThinProgressBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            // 轨道由 OnPaint 铺满整个客户区，这里只保证 Control 接受该背景值。
            BackColor = Color.White;
            AccessibleRole = AccessibleRole.ProgressBar;
            Size = new Size(120, 8);
        }

        /// <summary>填充色，跟随主题；轨道始终铺满，改这里即可换配色。</summary>
        internal Color FillColor
        {
            get { return _fillColor; }
            set { _fillColor = value; Invalidate(); }
        }

        internal int Value
        {
            get { return _value; }
            set
            {
                int next = Math.Max(0, Math.Min(100, value));
                if (next == _value) return;
                _value = next;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            var track = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
            using (var back = new SolidBrush(Color.FromArgb(238, 238, 238)))
                graphics.FillRectangle(back, track);
            int fill = (int)Math.Round(track.Width * _value / 100.0);
            if (fill > 0)
            {
                int inner = Math.Max(1, track.Height - 2);
                using (var brush = new SolidBrush(_fillColor))
                    graphics.FillRectangle(brush, new Rectangle(track.X + 1, track.Y + 1, Math.Min(fill, track.Width - 2), inner));
            }
            using (var pen = new Pen(Color.FromArgb(210, 210, 210)))
                graphics.DrawRectangle(pen, track);
        }
    }
}
