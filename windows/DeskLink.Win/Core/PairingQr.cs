using System;
using System.Drawing;
using QRCoder;

namespace DeskLink.Core
{
    internal static class PairingQr
    {
        public static Bitmap Create(string text, int pixelsPerModule = 5)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                using (var generator = new QRCodeGenerator())
                using (var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M))
                using (var code = new QRCode(data))
                {
                    return code.GetGraphic(pixelsPerModule, Color.Black, Color.White, true);
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
