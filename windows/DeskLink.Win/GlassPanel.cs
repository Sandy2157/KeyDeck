using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DeskLink
{
    internal sealed class GlassPanel : Panel
    {
        public int Radius { get; set; } = 14;
        public Color FillTop { get; set; } = Theme.CardTop;
        public Color FillBottom { get; set; } = Theme.CardTop;
        public Color BorderColor { get; set; } = Theme.CardBorder;

        public GlassPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
            Padding = new Padding(18);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Solid base colour so transparent child labels blend with the card.
            e.Graphics.Clear(FillTop);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(1, 1, Width - 3, Height - 3);
            using (var path = RoundRect(rect, Radius))
            using (var brush = new LinearGradientBrush(rect, FillTop, FillBottom, 90f))
            using (var pen = new Pen(BorderColor, 1f))
            {
                e.Graphics.FillPath(brush, path);
                e.Graphics.DrawPath(pen, path);
                // subtle frosted highlight along the top edge
                using (var highlight = new Pen(Color.FromArgb(170, 255, 255, 255), 1f))
                    e.Graphics.DrawLine(highlight, rect.Left + Radius, rect.Top + 1, rect.Right - Radius, rect.Top + 1);
            }
        }

        protected override void OnResize(EventArgs eventargs)
        {
            base.OnResize(eventargs);
            if (Width > 4 && Height > 4)
            {
                using (var path = RoundRect(new Rectangle(0, 0, Width, Height), Radius))
                {
                    var previous = Region;
                    Region = new Region(path);
                    if (previous != null) previous.Dispose();
                }
            }
        }

        private static GraphicsPath RoundRect(Rectangle bounds, int radius)
        {
            int d = Math.Max(2, radius * 2);
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
