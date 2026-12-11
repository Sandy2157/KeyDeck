using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DeskLink.Core
{
    internal static class Protocol
    {
        public const int DefaultPort = 47821;
        public const int DiscoveryPort = 47822;
        public const string DiscoveryProbe = "DESKLINK_DISCOVER_V1";
        public const int MaxFrame = 4 * 1024 * 1024;
        public const int MaxClipboardChars = 2 * 1024 * 1024;
        public const string Version = "1.0.0";

        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        public static async Task<Dictionary<string, object>> ReadFrameAsync(Stream stream, CancellationToken token)
        {
            byte[] header = await ReadExactAsync(stream, 4, token).ConfigureAwait(false);
            int length = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
            if (length <= 0 || length > MaxFrame)
                throw new InvalidDataException("非法帧长度: " + length);

            byte[] payload = await ReadExactAsync(stream, length, token).ConfigureAwait(false);
            string json = Utf8.GetString(payload);
            var obj = Json.ParseObject(json);
            if (obj == null)
                throw new InvalidDataException("帧不是 JSON 对象");
            return obj;
        }

        public static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken token)
        {
            byte[] buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                token.ThrowIfCancellationRequested();
                int read = await stream.ReadAsync(buffer, offset, count - offset, token).ConfigureAwait(false);
                if (read <= 0) throw new EndOfStreamException("连接已断开");
                offset += read;
            }
            return buffer;
        }

        public static async Task WriteFrameAsync(Stream stream, object value, CancellationToken token)
        {
            byte[] payload = Utf8.GetBytes(Json.Serialize(value));
            if (payload.Length > MaxFrame)
                throw new InvalidDataException("发送帧过大");
            byte[] header = new byte[4];
            header[0] = (byte)(payload.Length >> 24);
            header[1] = (byte)(payload.Length >> 16);
            header[2] = (byte)(payload.Length >> 8);
            header[3] = (byte)payload.Length;
            await stream.WriteAsync(header, 0, 4, token).ConfigureAwait(false);
            await stream.WriteAsync(payload, 0, payload.Length, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        public static Dictionary<string, object> Message(string type)
        {
            return new Dictionary<string, object> { { "type", type } };
        }

        public static Dictionary<string, object> Message(string type, string key, object value)
        {
            var msg = Message(type);
            if (value != null) msg[key] = value;
            return msg;
        }

        public static string SafeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) name = "file";
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            name = name.Trim().TrimEnd('.');
            if (name.Length == 0) name = "file";
            if (name.Length > 160) name = name.Substring(name.Length - 160);
            return name;
        }

        public static string UniquePath(string folder, string fileName)
        {
            string candidate = Path.Combine(folder, fileName);
            if (!File.Exists(candidate)) return candidate;
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            for (int i = 2; i < 10000; i++)
            {
                candidate = Path.Combine(folder, stem + " (" + i + ")" + ext);
                if (!File.Exists(candidate)) return candidate;
            }
            return Path.Combine(folder, Guid.NewGuid().ToString("N") + ext);
        }

        public static string HumanSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return unit == 0 ? ((long)value) + " B" : value.ToString("0.0") + " " + units[unit];
        }
    }
}
