using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DeskLink.Core
{
    /// <summary>
    /// Small HTTP + WebSocket gateway. The browser page talks the same JSON
    /// protocol as the Android client through a loopback TCP bridge, so it can
    /// use the existing authentication, clipboard, action and shortcut paths.
    /// File upload/download is deliberately HTTP based.
    /// </summary>
    internal sealed class WebRemoteServer : IDisposable
    {
        public const int Port = 47824;
        private readonly AppSettings _settings;
        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private Task _loop;

        public bool IsRunning { get; private set; }
        /// <summary>Called when the web page posts text (HTTP fallback when WS is unavailable).</summary>
        public Action<string> TextFromWeb;
        private sealed class DownloadEntry
        {
            public string Path;
            public DateTime ExpiresUtc;
        }
        private static readonly TimeSpan DownloadLifetime = TimeSpan.FromMinutes(10);
        private readonly object _downloadGate = new object();
        private readonly Dictionary<string, DownloadEntry> _downloads =
            new Dictionary<string, DownloadEntry>(StringComparer.Ordinal);
        private sealed class LoginAttempt
        {
            public int Fails;
            public DateTime LastUtc;
            public DateTime BlockedUntilUtc;
        }
        private readonly object _loginGate = new object();
        private readonly Dictionary<string, LoginAttempt> _loginAttempts =
            new Dictionary<string, LoginAttempt>(StringComparer.OrdinalIgnoreCase);
        private readonly object _textLock = new object();
        private long _textSeq;
        private string _lastText = "";

        public WebRemoteServer(AppSettings settings)
        {
            _settings = settings;
        }

        public void Start()
        {
            if (IsRunning) return;
            try
            {
                _listener = new TcpListener(IPAddress.Any, Port);
                _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listener.Start();
                _cts = new CancellationTokenSource();
                IsRunning = true;
                _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
                Log.Info("Web 控制台已启动: http://电脑IP:" + Port);
            }
            catch (Exception ex)
            {
                IsRunning = false;
                Log.Warn("Web 控制台启动失败: " + ex.Message);
                try { if (_listener != null) _listener.Stop(); } catch { }
                _listener = null;
            }
        }

        public void SetText(string text)
        {
            lock (_textLock)
            {
                _lastText = text ?? "";
                _textSeq++;
            }
            Log.Info("Web 文本已更新: " + (text ?? "").Length + " 字");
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
            lock (_downloadGate) _downloads.Clear();
        }

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { if (token.IsCancellationRequested) break; continue; }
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
                    stream.ReadTimeout = 8000;
                    string header = await ReadHeadersAsync(stream, token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(header)) return;
                    string first = header.Split(new[] { "\r\n" }, StringSplitOptions.None)[0];
                    string[] parts = first.Split(' ');
                    if (parts.Length < 2) return;
                    string method = parts[0];
                    string path = parts[1].Split('?')[0];
                    string query = parts[1].IndexOf('?') >= 0 ? parts[1].Substring(parts[1].IndexOf('?') + 1) : "";
                    string remote = "?";
                    try { remote = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString(); } catch { }
                    bool authed = IsAuthorized(header, query);

                    if (path.Equals("/api/login", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        await HandleLoginAsync(stream, header, remote, token).ConfigureAwait(false);
                        return;
                    }

                    if (path.Equals("/ws", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!authed)
                        {
                            // Complete the upgrade and answer with a protocol-level
                            // error so the page can clear its stale token instead of
                            // retrying a 401 forever.
                            await RejectWebSocketAsync(stream, header, token).ConfigureAwait(false);
                            return;
                        }
                        await HandleWebSocketAsync(client, stream, header, token, QueryValue(query, "token")).ConfigureAwait(false);
                        return;
                    }

                    if (path.Equals("/upload", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        if (!authed)
                        {
                            await WriteUnauthorizedAsync(stream).ConfigureAwait(false);
                            return;
                        }
                        await HandleUploadAsync(stream, header, query, token).ConfigureAwait(false);
                        return;
                    }
                    if (path.Equals("/download", StringComparison.OrdinalIgnoreCase))
                    {
                        await HandleDownloadAsync(stream, query, token).ConfigureAwait(false);
                        return;
                    }
                    if (path.Equals("/files", StringComparison.OrdinalIgnoreCase))
                    {
                        // The shared receive folder is no longer exposed to the web page.
                        await WriteResponseAsync(stream, "404 Not Found", "text/plain",
                            Encoding.UTF8.GetBytes("Not found")).ConfigureAwait(false);
                        return;
                    }
                    if (path.Equals("/api/text", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!authed)
                        {
                            await WriteUnauthorizedAsync(stream).ConfigureAwait(false);
                            return;
                        }
                        if (method == "POST")
                        {
                            int length = HeaderInt(header, "Content-Length");
                            if (length <= 0 || length > Protocol.MaxClipboardChars)
                            {
                                await WriteJsonAsync(stream, "{\"ok\":false,\"error\":\"文本为空或超过 2 MiB\"}").ConfigureAwait(false);
                                return;
                            }
                            byte[] body = new byte[length];
                            using (var textCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                            {
                                textCts.CancelAfter(TimeSpan.FromSeconds(15));
                                if (!await ReadExactAsync(stream, body, length, textCts.Token).ConfigureAwait(false))
                                    return;
                            }
                            string posted = Encoding.UTF8.GetString(body);
                            var handler = TextFromWeb;
                            if (handler != null)
                            {
                                try { handler(posted); } catch { }
                            }
                            await WriteJsonAsync(stream, "{\"ok\":true}").ConfigureAwait(false);
                            return;
                        }
                        long seq;
                        string text;
                        lock (_textLock) { seq = _textSeq; text = _lastText; }
                        await WriteJsonAsync(stream, "{\"seq\":" + seq + ",\"text\":" + JsonQuote(text) + "}").ConfigureAwait(false);
                        return;
                    }

                    string html = LoadPage();
                    await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html)).ConfigureAwait(false);
                }
            }
            catch { }
        }

        private static bool IsAuthorized(string header, string query)
        {
            string token = HeaderValue(header, "X-Web-Token");
            if (string.IsNullOrEmpty(token)) token = QueryValue(query, "token");
            return WebSessions.IsValid(token);
        }

        private static Task WriteUnauthorizedAsync(Stream stream)
        {
            return WriteResponseAsync(stream, "401 Unauthorized", "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"需要先使用配对码登录\"}"));
        }

        private async Task HandleLoginAsync(Stream stream, string header, string remote, CancellationToken token)
        {
            int length = HeaderInt(header, "Content-Length");
            if (length <= 0 || length > 4096)
            {
                await WriteResponseAsync(stream, "400 Bad Request", "application/json; charset=utf-8",
                    Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"请求无效\"}")).ConfigureAwait(false);
                return;
            }
            string contentType = HeaderValue(header, "Content-Type");
            if (contentType.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) < 0)
            {
                await WriteResponseAsync(stream, "415 Unsupported Media Type", "application/json; charset=utf-8",
                    Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"需要 JSON\"}")).ConfigureAwait(false);
                return;
            }
            if (IsLoginBlocked(remote))
            {
                await WriteResponseAsync(stream, "429 Too Many Requests", "application/json; charset=utf-8",
                    Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"尝试次数过多，请稍后再试\"}")).ConfigureAwait(false);
                return;
            }

            byte[] body = new byte[length];
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                if (!await ReadExactAsync(stream, body, length, cts.Token).ConfigureAwait(false)) return;
            }
            var obj = Json.ParseObject(Encoding.UTF8.GetString(body));
            if (obj == null)
            {
                await WriteResponseAsync(stream, "400 Bad Request", "application/json; charset=utf-8",
                    Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"请求无效\"}")).ConfigureAwait(false);
                return;
            }

            string code = (Json.Str(obj, "code") ?? "").Trim();
            bool ok = !_settings.RequirePairing || FixedTimeEquals(code, _settings.PairCode);
            if (!ok)
            {
                NoteLoginFailure(remote);
                await WriteResponseAsync(stream, "401 Unauthorized", "application/json; charset=utf-8",
                    Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"配对码错误\"}")).ConfigureAwait(false);
                Log.Warn("网页端配对失败: " + remote);
                return;
            }

            ClearLoginFailures(remote);
            string session = WebSessions.Create();
            if (_settings.RequirePairing)
            {
                _settings.PairCode = AppSettings.NewPairCode();
                try { _settings.Save(); } catch { }
            }
            Log.Info("网页端已通过配对码登录");
            await WriteJsonAsync(stream,
                "{\"ok\":true,\"token\":" + JsonQuote(session) +
                ",\"server\":" + JsonQuote(_settings.ServerName) +
                ",\"version\":" + JsonQuote(Protocol.Version) + "}").ConfigureAwait(false);
        }

        private bool IsLoginBlocked(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return false;
            lock (_loginGate)
            {
                LoginAttempt attempt;
                return _loginAttempts.TryGetValue(ip, out attempt) && attempt.BlockedUntilUtc > DateTime.UtcNow;
            }
        }

        private void NoteLoginFailure(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return;
            lock (_loginGate)
            {
                if (_loginAttempts.Count > 256)
                {
                    var stale = new List<string>();
                    foreach (var pair in _loginAttempts)
                        if ((DateTime.UtcNow - pair.Value.LastUtc).TotalMinutes > 30) stale.Add(pair.Key);
                    foreach (var key in stale) _loginAttempts.Remove(key);
                }
                LoginAttempt attempt;
                if (!_loginAttempts.TryGetValue(ip, out attempt))
                {
                    attempt = new LoginAttempt();
                    _loginAttempts[ip] = attempt;
                }
                attempt.Fails++;
                attempt.LastUtc = DateTime.UtcNow;
                if (attempt.Fails >= 10)
                {
                    attempt.BlockedUntilUtc = DateTime.UtcNow.AddMinutes(5);
                    attempt.Fails = 0;
                }
            }
        }

        private void ClearLoginFailures(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return;
            lock (_loginGate) _loginAttempts.Remove(ip);
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static async Task<string> ReadHeadersAsync(Stream stream, CancellationToken token)
        {
            var bytes = new List<byte>(1024);
            var one = new byte[1];
            var started = Environment.TickCount;
            while (bytes.Count < 32768)
            {
                if (Environment.TickCount - started > 10000)
                    throw new TimeoutException("读取 HTTP 头超时");
                int n = await stream.ReadAsync(one, 0, 1, token).ConfigureAwait(false);
                if (n <= 0) break;
                bytes.Add(one[0]);
                int c = bytes.Count;
                if (c >= 4 && bytes[c - 4] == 13 && bytes[c - 3] == 10 && bytes[c - 2] == 13 && bytes[c - 1] == 10)
                    break;
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        private const long MaxUploadBytes = 512L * 1024 * 1024;

        private async Task HandleUploadAsync(Stream stream, string header, string query, CancellationToken token)
        {
            string name = QueryValue(query, "name");
            name = SafeName(name);
            string lengthHeader = HeaderValue(header, "Content-Length");
            int length = HeaderInt(header, "Content-Length");
            bool chunked = HeaderValue(header, "Transfer-Encoding").IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!chunked && string.IsNullOrEmpty(lengthHeader))
            {
                await WriteJsonAsync(stream, "{\"ok\":false,\"error\":\"缺少 Content-Length\"}").ConfigureAwait(false);
                return;
            }
            if (!chunked && length > MaxUploadBytes)
            {
                await WriteJsonAsync(stream, "{\"ok\":false,\"error\":\"文件超过 512MB\"}").ConfigureAwait(false);
                return;
            }
            _settings.EnsureReceiveFolder();
            string target = UniquePath(_settings.ReceiveFolder, name);
            // Write to a .part file first so an interrupted upload never leaves a
            // truncated file that looks complete in the file list.
            string part = target + ".part";
            try
            {
                using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (chunked)
                        await CopyChunkedAsync(stream, file, token).ConfigureAwait(false);
                    else if (length > 0)
                        await CopyExactAsync(stream, file, length, token).ConfigureAwait(false);
                }
                File.Move(part, target);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(part)) File.Delete(part); } catch { }
                try
                {
                    await WriteJsonAsync(stream, "{\"ok\":false,\"error\":" + JsonQuote(ex.Message) + "}").ConfigureAwait(false);
                }
                catch { }
                Log.Warn("Web 上传中断，已清理临时文件: " + ex.Message);
                return;
            }
            Log.Info("Web 端上传文件: " + Path.GetFileName(target));
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "/select,\"" + target + "\"",
                    UseShellExecute = true
                });
            }
            catch { }
            string json = "{\"ok\":true,\"name\":" + JsonQuote(Path.GetFileName(target)) + "}";
            await WriteJsonAsync(stream, json).ConfigureAwait(false);
        }

        private async Task HandleDownloadAsync(Stream stream, string query, CancellationToken token)
        {
            string path = ResolveDownload(QueryValue(query, "token"));
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                await WriteResponseAsync(stream, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("Not found")).ConfigureAwait(false);
                return;
            }
            string name = Path.GetFileName(path);
            var info = new FileInfo(path);
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\n");
            sb.Append("Content-Length: ").Append(info.Length).Append("\r\n");
            sb.Append("Cache-Control: no-store\r\nConnection: close\r\n");
            string asciiName = Encoding.ASCII.GetString(Encoding.ASCII.GetBytes(name))
                .Replace("\"", "").Replace("\r", "").Replace("\n", "");
            sb.Append("Content-Disposition: attachment; filename=\"").Append(asciiName)
              .Append("\"; filename*=UTF-8''").Append(Uri.EscapeDataString(name)).Append("\r\n\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
            // Stream the file instead of loading it fully into a byte[] (512 MB
            // uploads would otherwise exhaust the 32-bit process address space).
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                await file.CopyToAsync(stream, 65536, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        /// <summary>Issues a one-time download token so the web page can only fetch
        /// files that the desktop explicitly sent to it.</summary>
        private string RegisterDownload(string path)
        {
            string token = Guid.NewGuid().ToString("N");
            lock (_downloadGate)
            {
                if (_downloads.Count > 128)
                {
                    var expired = new List<string>();
                    foreach (var pair in _downloads)
                        if (pair.Value.ExpiresUtc <= DateTime.UtcNow) expired.Add(pair.Key);
                    foreach (var key in expired) _downloads.Remove(key);
                }
                _downloads[token] = new DownloadEntry
                {
                    Path = path,
                    ExpiresUtc = DateTime.UtcNow.Add(DownloadLifetime)
                };
            }
            return token;
        }

        private string ResolveDownload(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            lock (_downloadGate)
            {
                DownloadEntry entry;
                if (!_downloads.TryGetValue(token, out entry)) return null;
                if (entry.ExpiresUtc <= DateTime.UtcNow)
                {
                    _downloads.Remove(token);
                    return null;
                }
                _downloads.Remove(token);
                return entry.Path;
            }
        }

        private string LoadPage()
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "web", "index.html");
                if (File.Exists(path)) return File.ReadAllText(path, Encoding.UTF8);
            }
            catch { }
            return "<!doctype html><meta charset='utf-8'><h2>KeyDeck Web</h2><p>web/index.html 未找到。</p>";
        }

        private static async Task RejectWebSocketAsync(Stream stream, string header, CancellationToken token)
        {
            string key = HeaderValue(header, "Sec-WebSocket-Key");
            if (string.IsNullOrEmpty(key)) return;
            string accept = Convert.ToBase64String(SHA1.Create().ComputeHash(
                Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            string response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
            byte[] head = Encoding.ASCII.GetBytes(response);
            await stream.WriteAsync(head, 0, head.Length, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
            string json = "{\"type\":\"hello_err\",\"reason\":\"auth_required\",\"message\":\"网页登录已失效，请重新输入配对码\"}";
            await WriteWsFrameAsync(stream, 1, Encoding.UTF8.GetBytes(json), token).ConfigureAwait(false);
        }

        private async Task HandleWebSocketAsync(TcpClient client, Stream stream, string header, CancellationToken token, string webToken)
        {
            string key = HeaderValue(header, "Sec-WebSocket-Key");
            if (string.IsNullOrEmpty(key)) return;
            string accept = Convert.ToBase64String(SHA1.Create().ComputeHash(
                Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            string response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
            byte[] head = Encoding.ASCII.GetBytes(response);
            await stream.WriteAsync(head, 0, head.Length, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);

            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, _settings.Port).ConfigureAwait(false);
                tcp.NoDelay = true;
                using (var tcpStream = tcp.GetStream())
                {
                    var wsToTcp = PumpWsToTcpAsync(stream, tcpStream, token, webToken);
                    var tcpToWs = PumpTcpToWsAsync(tcpStream, stream, token);
                    await Task.WhenAny(wsToTcp, tcpToWs).ConfigureAwait(false);
                }
            }
        }

        private static async Task PumpWsToTcpAsync(Stream ws, Stream tcp, CancellationToken token, string webToken)
        {
            try
            {
                bool first = true;
                while (!token.IsCancellationRequested)
                {
                    var frame = await ReadWsFrameAsync(ws, token).ConfigureAwait(false);
                    if (frame == null) break;
                    if (frame.Opcode == 8) break;
                    if (frame.Opcode == 9)
                    {
                        await WriteWsFrameAsync(ws, 10, frame.Payload, token).ConfigureAwait(false);
                        continue;
                    }
                    if (frame.Opcode != 1 || frame.Payload == null) continue;
                    byte[] payload = frame.Payload;
                    if (first)
                    {
                        // Mark the bridged hello as a web session and attach the
                        // server-issued token so LinkServer can verify it instead
                        // of trusting loopback peers.
                        first = false;
                        var hello = Json.ParseObject(Encoding.UTF8.GetString(payload));
                        if (hello != null)
                        {
                            hello["platform"] = "web";
                            hello["webToken"] = webToken;
                            payload = Encoding.UTF8.GetBytes(Json.Serialize(hello));
                        }
                    }
                    // Protocol frame: 4-byte big endian length + UTF-8 JSON.
                    byte[] length = new byte[4];
                    int n = payload.Length;
                    length[0] = (byte)(n >> 24); length[1] = (byte)(n >> 16); length[2] = (byte)(n >> 8); length[3] = (byte)n;
                    await tcp.WriteAsync(length, 0, 4, token).ConfigureAwait(false);
                    await tcp.WriteAsync(payload, 0, n, token).ConfigureAwait(false);
                    await tcp.FlushAsync(token).ConfigureAwait(false);
                }
            }
            catch { }
        }

        private async Task PumpTcpToWsAsync(Stream tcp, Stream ws, CancellationToken token)
        {
            try
            {
                var len = new byte[4];
                while (!token.IsCancellationRequested)
                {
                    if (!await ReadExactAsync(tcp, len, 4, token).ConfigureAwait(false)) break;
                    int size = (len[0] << 24) | (len[1] << 16) | (len[2] << 8) | len[3];
                    if (size <= 0 || size > 8 * 1024 * 1024) break;
                    var payload = new byte[size];
                    if (!await ReadExactAsync(tcp, payload, size, token).ConfigureAwait(false)) break;
                    string json;
                    try { json = Encoding.UTF8.GetString(payload); }
                    catch { continue; }
                    // If the desktop starts sending a raw file, drain its bytes so the stream stays aligned.
                    if (json.IndexOf("\"file_begin\"", StringComparison.Ordinal) >= 0)
                    {
                        var dict = Json.ParseObject(json);
                        long total = Json.Long(dict, "size");
                        string name = SafeName(Json.Str(dict, "name"));
                        if (total >= 0 && total <= 512L * 1024 * 1024 && !string.IsNullOrEmpty(name))
                        {
                            _settings.EnsureReceiveFolder();
                            string target = UniquePath(_settings.ReceiveFolder, name);
                            string part = target + ".part";
                            bool saved = false;
                            try
                            {
                                using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                {
                                    long left = total;
                                    var buffer = new byte[65536];
                                    while (left > 0)
                                    {
                                        int want = (int)Math.Min(left, buffer.Length);
                                        if (!await ReadExactAsync(tcp, buffer, want, token).ConfigureAwait(false))
                                            break;
                                        await file.WriteAsync(buffer, 0, want, token).ConfigureAwait(false);
                                        left -= want;
                                    }
                                    saved = left == 0;
                                }
                                if (saved) File.Move(part, target);
                            }
                            catch { saved = false; }
                            finally
                            {
                                if (!saved)
                                {
                                    try { if (File.Exists(part)) File.Delete(part); } catch { }
                                }
                            }
                            if (!saved)
                            {
                                Log.Warn("Web 文件接收中断，已清理未完成文件: " + name);
                                return;
                            }
                            Log.Info("Web 端接收文件: " + Path.GetFileName(target));
                            string fileId = Json.Str(dict, "id");
                            string downloadToken = RegisterDownload(target);
                            string offer = "{\"type\":\"file_offer\",\"name\":" + JsonQuote(Path.GetFileName(target)) +
                                ",\"size\":" + total + ",\"url\":\"/download?token=" + downloadToken +
                                "&name=" + Uri.EscapeDataString(Path.GetFileName(target)) + "\"}";
                            await WriteWsFrameAsync(ws, 1, Encoding.UTF8.GetBytes(offer), token).ConfigureAwait(false);
                            if (!string.IsNullOrEmpty(fileId))
                            {
                                byte[] ack = Encoding.UTF8.GetBytes("{\"type\":\"file_done\",\"id\":" +
                                    JsonQuote(fileId) + ",\"ok\":true}");
                                byte[] head = new byte[4];
                                head[0] = (byte)(ack.Length >> 24); head[1] = (byte)(ack.Length >> 16);
                                head[2] = (byte)(ack.Length >> 8); head[3] = (byte)ack.Length;
                                await tcp.WriteAsync(head, 0, head.Length, token).ConfigureAwait(false);
                                await tcp.WriteAsync(ack, 0, ack.Length, token).ConfigureAwait(false);
                                await tcp.FlushAsync(token).ConfigureAwait(false);
                            }
                            continue;
                        }
                        // Unknown/oversized file metadata: drain to stay aligned, then
                        // tell both sides it failed instead of silently dropping it.
                        string rejectedId = Json.Str(dict, "id");
                        long declaredTotal = total;
                        while (total > 0)
                        {
                            int chunk = (int)Math.Min(total, 65536);
                            var skip = new byte[chunk];
                            if (!await ReadExactAsync(tcp, skip, chunk, token).ConfigureAwait(false)) return;
                            total -= chunk;
                        }
                        string reason = declaredTotal > 512L * 1024 * 1024 ? "文件超过 512MB" : "文件名无效";
                        try
                        {
                            await WriteWsFrameAsync(ws, 1, Encoding.UTF8.GetBytes(
                                "{\"type\":\"toast\",\"text\":" + JsonQuote("网页端无法接收该文件：" + reason) + "}"), token).ConfigureAwait(false);
                        }
                        catch { }
                        if (!string.IsNullOrEmpty(rejectedId))
                        {
                            byte[] nack = Encoding.UTF8.GetBytes("{\"type\":\"file_done\",\"id\":" +
                                JsonQuote(rejectedId) + ",\"ok\":false,\"error\":" + JsonQuote(reason) + "}");
                            byte[] nhead = new byte[4];
                            nhead[0] = (byte)(nack.Length >> 24); nhead[1] = (byte)(nack.Length >> 16);
                            nhead[2] = (byte)(nack.Length >> 8); nhead[3] = (byte)nack.Length;
                            await tcp.WriteAsync(nhead, 0, nhead.Length, token).ConfigureAwait(false);
                            await tcp.WriteAsync(nack, 0, nack.Length, token).ConfigureAwait(false);
                            await tcp.FlushAsync(token).ConfigureAwait(false);
                        }
                        continue;
                    }
                    await WriteWsFrameAsync(ws, 1, payload, token).ConfigureAwait(false);
                }
            }
            catch { }
        }

        private sealed class WsFrame
        {
            public int Opcode;
            public byte[] Payload;
        }

        private static async Task<WsFrame> ReadWsFrameAsync(Stream stream, CancellationToken token)
        {
            var head = new byte[2];
            if (!await ReadExactAsync(stream, head, 2, token).ConfigureAwait(false)) return null;
            int opcode = head[0] & 0x0F;
            bool masked = (head[1] & 0x80) != 0;
            long len = head[1] & 0x7F;
            if (len == 126)
            {
                var ext = new byte[2];
                if (!await ReadExactAsync(stream, ext, 2, token).ConfigureAwait(false)) return null;
                len = (ext[0] << 8) | ext[1];
            }
            else if (len == 127)
            {
                var ext = new byte[8];
                if (!await ReadExactAsync(stream, ext, 8, token).ConfigureAwait(false)) return null;
                len = 0;
                for (int i = 0; i < 8; i++) len = (len << 8) | ext[i];
            }
            if (len < 0 || len > 4 * 1024 * 1024) return null;
            var mask = new byte[4];
            if (masked && !await ReadExactAsync(stream, mask, 4, token).ConfigureAwait(false)) return null;
            var payload = new byte[(int)len];
            if (len > 0 && !await ReadExactAsync(stream, payload, payload.Length, token).ConfigureAwait(false)) return null;
            if (masked)
                for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];
            return new WsFrame { Opcode = opcode, Payload = payload };
        }

        private static async Task WriteWsFrameAsync(Stream stream, int opcode, byte[] payload, CancellationToken token)
        {
            if (payload == null) payload = new byte[0];
            using (var ms = new MemoryStream())
            {
                ms.WriteByte((byte)(0x80 | opcode));
                if (payload.Length < 126) ms.WriteByte((byte)payload.Length);
                else if (payload.Length <= 65535)
                {
                    ms.WriteByte(126);
                    ms.WriteByte((byte)(payload.Length >> 8));
                    ms.WriteByte((byte)payload.Length);
                }
                else
                {
                    ms.WriteByte(127);
                    long n = payload.Length;
                    for (int i = 7; i >= 0; i--) ms.WriteByte((byte)(n >> (i * 8)));
                }
                ms.Write(payload, 0, payload.Length);
                byte[] data = ms.ToArray();
                await stream.WriteAsync(data, 0, data.Length, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
        }

        private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken token)
        {
            int total = 0;
            while (total < count)
            {
                int n = await stream.ReadAsync(buffer, total, count - total, token).ConfigureAwait(false);
                if (n <= 0) return false;
                total += n;
            }
            return true;
        }

        private static async Task CopyExactAsync(Stream from, Stream to, int count, CancellationToken token)
        {
            var buffer = new byte[65536];
            int remaining = count;
            while (remaining > 0)
            {
                int n = await from.ReadAsync(buffer, 0, Math.Min(buffer.Length, remaining), token).ConfigureAwait(false);
                if (n <= 0) throw new EndOfStreamException();
                await to.WriteAsync(buffer, 0, n, token).ConfigureAwait(false);
                remaining -= n;
            }
        }

        // Some mobile browsers (including OpenHarmony's browser) send uploads
        // with Transfer-Encoding: chunked instead of Content-Length.
        private static async Task CopyChunkedAsync(Stream from, Stream to, CancellationToken token)
        {
            long total = 0;
            while (true)
            {
                string line = await ReadAsciiLineAsync(from, token).ConfigureAwait(false);
                int semi = line.IndexOf(';');
                string sizeText = (semi >= 0 ? line.Substring(0, semi) : line).Trim();
                int size;
                if (!int.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out size) || size < 0)
                    throw new InvalidDataException("invalid chunk size");
                if (size == 0)
                {
                    while ((await ReadAsciiLineAsync(from, token).ConfigureAwait(false)).Length > 0) { }
                    return;
                }
                if (size > 16 * 1024 * 1024) throw new InvalidDataException("chunk too large");
                total += size;
                if (total > MaxUploadBytes) throw new InvalidDataException("上传超过 512MB");
                await CopyExactAsync(from, to, size, token).ConfigureAwait(false);
                await ReadAsciiLineAsync(from, token).ConfigureAwait(false);
            }
        }

        private static async Task<string> ReadAsciiLineAsync(Stream stream, CancellationToken token)
        {
            var bytes = new List<byte>(64);
            var one = new byte[1];
            while (bytes.Count < 32768)
            {
                int n = await stream.ReadAsync(one, 0, 1, token).ConfigureAwait(false);
                if (n <= 0) break;
                if (one[0] == (byte)'\n') break;
                if (one[0] != (byte)'\r') bytes.Add(one[0]);
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        private static async Task WriteResponseAsync(Stream stream, string status, string contentType, byte[] body, string disposition = null)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            sb.Append("Connection: close\r\n");
            if (!string.IsNullOrEmpty(disposition)) sb.Append("Content-Disposition: ").Append(disposition).Append("\r\n");
            sb.Append("\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static async Task WriteJsonAsync(Stream stream, string json)
        {
            await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json)).ConfigureAwait(false);
        }

        private static int HeaderInt(string headers, string name)
        {
            string value = HeaderValue(headers, name);
            int parsed;
            return int.TryParse(value, out parsed) ? parsed : 0;
        }

        private static string HeaderValue(string headers, string name)
        {
            foreach (string line in headers.Split(new[] { "\r\n" }, StringSplitOptions.None))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                if (line.Substring(0, colon).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(colon + 1).Trim();
            }
            return "";
        }

        private static string QueryValue(string query, string key)
        {
            foreach (string part in (query ?? "").Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                if (part.Substring(0, eq) == key)
                {
                    try { return Uri.UnescapeDataString(part.Substring(eq + 1)); }
                    catch { return part.Substring(eq + 1); }
                }
            }
            return "";
        }

        private static string SafeName(string name)
        {
            name = Path.GetFileName(name ?? "");
            if (string.IsNullOrWhiteSpace(name)) name = "web-upload.bin";
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name.Length > 180 ? name.Substring(0, 180) : name;
        }

        private static string UniquePath(string folder, string name)
        {
            string path = Path.Combine(folder, name);
            if (!File.Exists(path)) return path;
            string stem = Path.GetFileNameWithoutExtension(name);
            string ext = Path.GetExtension(name);
            for (int i = 2; i < 10000; i++)
            {
                path = Path.Combine(folder, stem + " (" + i + ")" + ext);
                if (!File.Exists(path)) return path;
            }
            return Path.Combine(folder, Guid.NewGuid().ToString("N") + ext);
        }

        private static string JsonQuote(string text)
        {
            if (text == null) return "\"\"";
            var sb = new StringBuilder(text.Length + 8);
            sb.Append('"');
            foreach (char c in text)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
