using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DeskLink
{
    internal static class AcrylicEffects
    {
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        /// <summary>Rounded window corners. No background blur: the DWM acrylic
        /// accents blank out the WinForms client, so the frosted look is painted
        /// by the app instead.</summary>
        public static void Apply(Form form, bool enabled)
        {
            if (form == null || !form.IsHandleCreated) return;
            try
            {
                int corners = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(form.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corners, sizeof(int));
            }
            catch { }
        }
    }
}
