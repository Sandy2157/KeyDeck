using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DeskLink.Core
{
    /// <summary>
    /// Serves the Android APK over a tiny HTTP server so a brand-new phone can
    /// install the app without USB or ADB.
    /// </summary>
    internal sealed class ApkShareServer : IDisposable
    {
        public const int Port = 47823;
        private readonly object _gate = new object();
        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private Task _loop;
        private string _apkPath;

        public bool IsRunning { get; private set; }
        public string ApkPath { get { return _apkPath; } }

        public void Start()
        {
            if (IsRunning) return;
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string[] candidates =
                {
                    Path.Combine(baseDir, "KeyDeck-android.apk"),
                    Path.Combine(baseDir, "KeyDeck.apk")
                };
                foreach (var candidate in candidates)
                {
                    if (File.Exists(candidate)) { _apkPath = candidate; break; }
                }
                if (_apkPath == null)
                {
                    Log.Info("未找到 KeyDeck-android.apk，手机安装包分享未启用");
                    return;
                }

                _listener = new TcpListener(IPAddress.Any, Port);
                _listener.Start();
                _cts = new CancellationTokenSource();
                IsRunning = true;
                _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
                Log.Info("手机安装包分享: http://电脑IP:" + Port + " (APK: " + Path.GetFileName(_apkPath) + ")");
            }
            catch (Exception ex)
            {
                IsRunning = false;
                Log.Warn("手机安装包分享启动失败: " + ex.Message);
                try { if (_listener != null) _listener.Stop(); } catch { }
                _listener = null;
            }
        }

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;
            try { if (_cts != null) _cts.Cancel(); } catch { }
            try { if (_listener != null) _listener.Stop(); } catch { }
            try { if (_loop != null) _loop.Wait(800); } catch { }
            _listener = null;
            _cts = null;
        }

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException)
                {
                    if (token.IsCancellationRequested) break;
                    continue;
                }
                catch { break; }
                var ignored = Task.Run(() => HandleAsync(client, token));
            }
        }

        private async Task HandleAsync(TcpClient client, CancellationToken token)
        {
            try
            {
                client.NoDelay = true;
                using (client)
                using (var stream = client.GetStream())
                {
                    stream.ReadTimeout = 4000;
                    string request = await ReadRequestAsync(stream, token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(request)) return;
                    string firstLine = request.Split(new[] { "\r\n" }, StringSplitOptions.None)[0];
                    string[] parts = firstLine.Split(' ');
                    if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteResponseAsync(stream, "405 Method Not Allowed", "text/plain", Encoding.UTF8.GetBytes("Method Not Allowed")).ConfigureAwait(false);
                        return;
                    }
                    string path = parts[1].Split('?')[0];
                    if (path == "/KeyDeck.apk" || path == "/keydeck.apk" || path == "/DeskLink.apk")
                    {
                        byte[] apk = File.ReadAllBytes(_apkPath);
                        await WriteResponseAsync(stream, "200 OK", "application/vnd.android.package-archive", apk, "attachment; filename=KeyDeck.apk").ConfigureAwait(false);
                    }
                    else
                    {
                        byte[] html = Encoding.UTF8.GetBytes(LandingHtml());
                        await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", html).ConfigureAwait(false);
                    }
                }
            }
            catch { }
        }

        private static async Task<string> ReadRequestAsync(Stream stream, CancellationToken token)
        {
            byte[] buffer = new byte[8192];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer, total, buffer.Length - total, token).ConfigureAwait(false);
                if (read <= 0) break;
                total += read;
                string text = Encoding.ASCII.GetString(buffer, 0, total);
                if (text.Contains("\r\n\r\n")) return text;
            }
            return total == 0 ? null : Encoding.ASCII.GetString(buffer, 0, total);
        }

        private static async Task WriteResponseAsync(Stream stream, string status, string contentType, byte[] body, string contentDisposition = null)
        {
            var headers = new StringBuilder();
            headers.Append("HTTP/1.1 ").Append(status).Append("\r\n");
            headers.Append("Content-Type: ").Append(contentType).Append("\r\n");
            headers.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            headers.Append("Cache-Control: no-store\r\n");
            headers.Append("Connection: close\r\n");
            if (!string.IsNullOrEmpty(contentDisposition))
                headers.Append("Content-Disposition: ").Append(contentDisposition).Append("\r\n");
            headers.Append("\r\n");
            byte[] head = Encoding.ASCII.GetBytes(headers.ToString());
            await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private string LandingHtml()
        {
            string name = Path.GetFileName(_apkPath);
            return "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">"
                + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
                + "<title>KeyDeck 安装</title><style>"
                + "body{font-family:system-ui,-apple-system,'Microsoft YaHei',sans-serif;background:#f5f7fb;margin:0;padding:28px;color:#1f2937}"
                + ".card{max-width:520px;margin:40px auto;background:#fff;border-radius:18px;padding:26px;box-shadow:0 12px 40px rgba(15,23,42,.08)}"
                + "h1{font-size:24px;margin:0 0 8px}p{color:#6b7280;line-height:1.65}"
                + "a{display:block;text-align:center;background:#2563eb;color:#fff;text-decoration:none;padding:14px;border-radius:12px;font-weight:700;margin:18px 0}"
                + "code{background:#f3f4f6;padding:2px 6px;border-radius:6px;font-size:13px}"
                + "</style></head><body><div class=\"card\"><h1>KeyDeck</h1>"
                + "<p>安卓安装包（" + name + "）。下载后打开文件安装；如果系统提示“未知来源”，允许浏览器安装应用即可。</p>"
                + "<a href=\"/DeskLink.apk\">下载 KeyDeck.apk</a>"
                + "<p>安装完成后，让手机和电脑连接同一个 Wi-Fi，打开 App 点“连接电脑”。<br>"
                + "首次连接需要电脑上显示的 6 位配对码。</p>"
                + "<p>不需要 USB，不需要 ADB。</p></div></body></html>";
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
