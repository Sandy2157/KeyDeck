using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DeskLink
{
    internal static class Theme
    {
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hWnd, string appName, string idList);

        public static void DarkenScrollbars(Control root)
        {
            if (root == null) return;
            // Light theme uses the native scrollbar colours; no dark theme override.
            foreach (Control child in root.Controls) DarkenScrollbars(child);
        }
        public static readonly Color Background = Color.FromArgb(244, 247, 252);
        public static readonly Color Surface = Color.White;
        public static readonly Color Input = Color.White;
        public static readonly Color Border = Color.FromArgb(226, 232, 240);
        public static readonly Color Text = Color.FromArgb(15, 23, 42);
        public static readonly Color Muted = Color.FromArgb(100, 116, 139);
        public static readonly Color Accent = Color.FromArgb(37, 99, 235);
        public static readonly Color Danger = Color.FromArgb(220, 38, 38);

        // Acrylic-style palette: soft gradient backdrop with frosted white cards.
        public static readonly Color BackdropTop = Color.FromArgb(235, 243, 255);
        public static readonly Color BackdropBottom = Color.FromArgb(248, 243, 255);
        public static readonly Color BackdropTopStrong = Color.FromArgb(188, 214, 255);
        public static readonly Color BackdropBottomStrong = Color.FromArgb(228, 208, 255);
        public static readonly Color CardTopStrong = Color.FromArgb(236, 243, 255);
        public static readonly Color CardBorderStrong = Color.FromArgb(176, 198, 230);
        public static readonly Color ChromeStrong = Color.FromArgb(232, 241, 255);
        public static bool StrongGlass;
        public static readonly Color CardTop = Color.FromArgb(253, 254, 255);
        public static readonly Color CardBottom = Color.FromArgb(243, 248, 254);
        public static readonly Color CardBorder = Color.FromArgb(214, 226, 242);
        public static readonly Color Chrome = Color.FromArgb(250, 252, 255);
        public static readonly Color ChromeBorder = Color.FromArgb(224, 234, 246);
        public static readonly Color NavActive = Color.FromArgb(231, 240, 255);
        public static readonly Color NavActiveStrong = Color.FromArgb(210, 226, 255);
        public static readonly Color ButtonFace = Color.FromArgb(244, 248, 254);
        public static readonly Color ButtonBorder = Color.FromArgb(218, 230, 244);

        /// <summary>Paints the static acrylic backdrop (gradient + two soft blobs).</summary>
        public static void PaintBackdrop(Graphics g, Rectangle bounds)
        {
            if (g == null || bounds.Width <= 1 || bounds.Height <= 1) return;
            // A single vertical gradient is deliberately used here. The previous
            // blobs/sheen were positioned relative to the page size, so switching
            // pages (different scrollbar widths) or maximizing made the patches
            // visibly jump around. A vertical gradient looks identical at any
            // width and repaints far cheaper.
            using (var fill = new LinearGradientBrush(bounds,
                StrongGlass ? BackdropTopStrong : BackdropTop,
                StrongGlass ? BackdropBottomStrong : BackdropBottom, 90f))
                g.FillRectangle(fill, bounds);
        }

        public static void Apply(Control root)
        {
            if (root == null) return;
            if (root is Form form)
            {
                form.BackColor = Background;
                form.ForeColor = Text;
            }
            else if (root is Label label)
            {
                if (label.ForeColor != Danger) label.ForeColor = Text;
            }
            else if (root is CheckBox check)
            {
                check.ForeColor = Text;
                check.BackColor = Color.Transparent;
            }
            else if (root is TextBox textBox)
            {
                textBox.BackColor = Input;
                textBox.ForeColor = Text;
                textBox.BorderStyle = BorderStyle.FixedSingle;
            }
            else if (root is ComboBox combo)
            {
                combo.BackColor = Input;
                combo.ForeColor = Text;
            }
            else if (root is Button button)
            {
                button.BackColor = Color.FromArgb(241, 245, 249);
                button.ForeColor = Text;
                button.FlatStyle = FlatStyle.Flat;
                button.FlatAppearance.BorderColor = Border;
            }
            else if (root is Panel panel && panel.BackColor != Color.Transparent)
            {
                panel.BackColor = Surface;
            }

            foreach (Control child in root.Controls) Apply(child);
        }
    }
}
