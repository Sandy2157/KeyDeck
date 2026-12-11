using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DeskLink
{
    internal sealed class WheelTextBox : TextBox
    {
        public ScrollableControl ScrollPage { get; set; }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (ScrollPage != null && AtVerticalBoundary(e.Delta))
            {
                WheelRouter.Forward(ScrollPage, e.Delta);
                return;
            }
            base.OnMouseWheel(e);
        }

        private bool AtVerticalBoundary(int delta)
        {
            try
            {
                var info = new SCROLLINFO
                {
                    cbSize = Marshal.SizeOf(typeof(SCROLLINFO)),
                    fMask = 0x17 // SIF_ALL
                };
                if (!GetScrollInfo(Handle, 1, ref info)) return true;
                if (info.nMax <= info.nMin) return true;
                if (delta > 0) return info.nPos <= info.nMin;
                return info.nPos + info.nPage >= info.nMax + 1;
            }
            catch
            {
                return true;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SCROLLINFO
        {
            public int cbSize;
            public uint fMask;
            public int nMin;
            public int nMax;
            public uint nPage;
            public int nPos;
            public int nTrackPos;
        }

        [DllImport("user32.dll")]
        private static extern bool GetScrollInfo(IntPtr hWnd, int nBar, ref SCROLLINFO info);
    }

    internal sealed class WheelListView : ListView
    {
        public ScrollableControl ScrollPage { get; set; }

        /// <summary>
        /// Return true to swallow the left-button press (e.g. a capsule toggle
        /// column) so the ListView never selects or flashes the whole row.
        /// </summary>
        public Func<Point, bool> LeftButtonDownFilter { get; set; }

        private const int WM_LBUTTONDOWN = 0x0201;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_LBUTTONDOWN && LeftButtonDownFilter != null)
            {
                int x = (short)((long)m.LParam & 0xFFFF);
                int y = (short)(((long)m.LParam >> 16) & 0xFFFF);
                if (LeftButtonDownFilter(new Point(x, y))) return;
            }
            base.WndProc(ref m);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (ScrollPage != null && AtVerticalBoundary(e.Delta))
            {
                WheelRouter.Forward(ScrollPage, e.Delta);
                return;
            }
            base.OnMouseWheel(e);
        }

        private bool AtVerticalBoundary(int delta)
        {
            if (Items.Count == 0 || TopItem == null) return true;
            if (delta > 0) return TopItem.Index <= 0;
            ListViewItem bottom = GetItemAt(1, ClientSize.Height - 2);
            return bottom == null || bottom.Index >= Items.Count - 1;
        }
    }

    internal static class WheelRouter
    {
        public static void Forward(ScrollableControl page, int delta)
        {
            if (page == null || !page.AutoScroll) return;
            int current = -page.AutoScrollPosition.Y;
            int max = Math.Max(0, page.VerticalScroll.Maximum - page.VerticalScroll.LargeChange);
            int next = Math.Max(0, Math.Min(max, current - delta));
            page.AutoScrollPosition = new Point(-page.AutoScrollPosition.X, next);
        }
    }
}
