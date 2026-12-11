using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace DeskLink.Core
{
    internal sealed class FileTransferInfo
    {
        public string Id { get; set; }
        public string PeerName { get; set; }
        public string FileName { get; set; }
        public string Path { get; set; }
        public bool IsReceive { get; set; }
        public long Total { get; set; }
        public long Transferred { get; set; }
        public bool Done { get; set; }
        public bool Failed { get; set; }
        public string Error { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }

    internal sealed class LinkServer : IDisposable
    {
        private readonly AppSettings _settings;
        private readonly PairStore _pairs;
        private readonly ClipboardManager _clipboard;
        private readonly object _peerGate = new object();
        private readonly List<IPeer> _peers = new List<IPeer>();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _fileAcks =
            new ConcurrentDictionary<string, TaskCompletionSource<bool>>();
        private sealed class PairAttempt
        {
            public int Failures;
            public DateTime LastUtc;
            public DateTime BlockedUntilUtc;
        }
        private readonly object _pairAttemptGate = new object();
        private readonly Dictionary<string, PairAttempt> _pairAttempts =
            new Dictionary<string, PairAttempt>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan WebBlockDuration = TimeSpan.FromMinutes(30);
        private readonly object _webBlockGate = new object();
        private DateTime _webBlockedUntil = DateTime.MinValue;
        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private Task _acceptTask;
        private Task _heartbeatTask;
        private bool _disposed;

        public LinkServer(AppSettings settings, PairStore pairs, ClipboardManager clipboard)
        {
            _settings = settings;
            _pairs = pairs;
            _clipboard = clipboard;
            _clipboard.LocalClipboardChanged += OnLocalClipboardChanged;
        }

        public bool IsRunning { get; private set; }
        public int Port { get { return _settings.Port; } }
        public event Action PeersChanged;
        public event Action<FileTransferInfo> TransferChanged;
        public event Action<string, string> FileReceived; // path, peer
        public event Action<string> ClipboardFromPhone;
        public event Action<string> PhoneTextReceived;
        public Func<string, bool> HotkeyRequested;
        public Func<string, string, bool> ActionCommandRequested;

        public List<IPeer> Peers
        {
            get { lock (_peerGate) return _peers.ToList(); }
        }

        public bool HasTcpPeer
        {
            get { lock (_peerGate) return _peers.Any(p => p.Channel == "WiFi"); }
        }

        public IPeer PrimaryPeer
        {
            get { lock (_peerGate) return _peers.FirstOrDefault(p => p.Channel == "WiFi") ?? _peers.FirstOrDefault(); }
        }

        public void Start()
        {
            if (IsRunning) return;
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, _settings.Port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            IsRunning = true;
            Log.Info("TCP 服务已启动，端口 " + _settings.Port);
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
            _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
        }

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;
            // Tell the phone this is an intentional stop, so it does not look connected.
            foreach (var peer in Peers)
            {
                try
                {
                    peer.SendAsync(new Dictionary<string, object>
                    {
                        { "type", "server_stop" },
                        { "reason", "电脑端服务已停止，请手动重新连接" }
                    }).Wait(500);
                }
                catch { }
            }
            try { if (_cts != null) _cts.Cancel(); } catch { }
            try { if (_listener != null) _listener.Stop(); } catch { }
            foreach (var peer in Peers)
            {
                try { peer.Close(); } catch { }
            }
            lock (_peerGate) _peers.Clear();
            try { if (_acceptTask != null) _acceptTask.Wait(1500); } catch { }
            try { if (_heartbeatTask != null) _heartbeatTask.Wait(1500); } catch { }
            _listener = null;
            _cts = null;
            Log.Info("TCP 服务已停止");
            RaisePeersChanged();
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
                catch (SocketException ex)
                {
                    if (token.IsCancellationRequested) break;
                    Log.Warn("接受连接失败: " + ex.Message);
                    continue;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    Log.Warn("接受连接异常: " + ex.Message);
                    continue;
                }
                var ignored = Task.Run(() => HandleTcpClientAsync(client, token));
            }
        }

        private async Task HandleTcpClientAsync(TcpClient client, CancellationToken token)
        {
            string remote = "?";
            TcpPeer peer = null;
            try
            {
                client.NoDelay = true;
                client.SendTimeout = 15000;
                remote = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();

                NetworkStream stream = client.GetStream();
                Dictionary<string, object> hello;
                try
                {
                    var readTask = Protocol.ReadFrameAsync(stream, token);
                    var completed = await Task.WhenAny(readTask, Task.Delay(10000, token)).ConfigureAwait(false);
                    if (completed != readTask) throw new TimeoutException("等待 hello 超时");
                    hello = await readTask.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Warn("来自 " + remote + " 的连接握手失败: " + ex.Message);
                    client.Close();
                    return;
                }

                if (Json.Str(hello, "type") != "hello")
                {
                    await SendHelloErrorAsync(stream, "bad_request", "第一条消息必须是 hello", token).ConfigureAwait(false);
                    client.Close();
                    return;
                }

                string deviceId = Json.Str(hello, "deviceId").Trim();
                string deviceName = Json.Str(hello, "deviceName", "Android").Trim();
                string tokenValue = Json.Str(hello, "token");
                string code = Json.Str(hello, "code");

                if (!IsValidDeviceId(deviceId))
                {
                    await SendHelloErrorAsync(stream, "bad_request", "设备 ID 无效", token).ConfigureAwait(false);
                    client.Close();
                    return;
                }
                if (deviceName.Length > 64) deviceName = deviceName.Substring(0, 64);

                bool authorized = _pairs.ValidateToken(deviceId, tokenValue);
                string issuedToken = null;
                bool webPlatform = string.Equals(Json.Str(hello, "platform"), "web", StringComparison.OrdinalIgnoreCase) &&
                                   (remote == "127.0.0.1" || remote == "::1" || remote == "::ffff:127.0.0.1");
                // The web console must present a session token issued by the
                // pairing-code login; loopback alone is no longer trusted.
                bool localWeb = webPlatform && WebSessions.IsValid(Json.Str(hello, "webToken"));
                if (webPlatform && !localWeb)
                {
                    await SendHelloErrorAsync(stream, "auth_required", "网页端需要先使用配对码登录", token).ConfigureAwait(false);
                    client.Close();
                    Log.Warn("拒绝未登录的网页端: " + deviceId);
                    return;
                }
                if (localWeb && IsWebBlocked(deviceId))
                {
                    await SendHelloErrorAsync(stream, "blocked", "电脑已断开此网页连接，请稍后或重启 KeyDeck 后再试", token).ConfigureAwait(false);
                    client.Close();
                    Log.Warn("拒绝已断开的网页端: " + deviceId);
                    return;
                }
                if (!authorized && localWeb)
                {
                    // The embedded Web console is served by this process and connects through loopback.
                    // As an alternate UI for the same PC, it does not need a phone pairing token.
                    authorized = true;
                    issuedToken = Tokens.New();
                    Log.Info("Web 控制台已连接（本机免配对）");
                }
                else if (!authorized)
                {
                    bool codeOk = !_settings.RequirePairing ||
                                  (!string.IsNullOrEmpty(code) && FixedTimeEquals(code, _settings.PairCode));
                    if (!codeOk)
                    {
                        if (IsPairBlocked(remote))
                            await SendHelloErrorAsync(stream, "busy", "配对尝试过多，请稍后再试", token).ConfigureAwait(false);
                        else
                            await SendHelloErrorAsync(stream, "pairing_required", "需要配对码", token).ConfigureAwait(false);
                        NotePairFailure(remote);
                        client.Close();
                        Log.Warn("拒绝未配对设备: " + deviceName + " (" + remote + ")");
                        return;
                    }
                    ClearPairFailures(remote);
                    issuedToken = Tokens.New();
                    _pairs.Upsert(deviceId, deviceName, issuedToken, remote);
                    // One-time code: after it is used, rotate immediately so it cannot pair a second device.
                    _settings.PairCode = AppSettings.NewPairCode();
                    try { _settings.Save(); } catch { }
                    Log.Info("已配对设备: " + deviceName + " (" + remote + ")" + "，配对码已更换");
                }
                else
                {
                    _pairs.Touch(deviceId, remote);
                    issuedToken = _pairs.Get(deviceId).Token;
                }

                peer = new TcpPeer(client, deviceId, deviceName, remote);
                peer.IsWeb = localWeb;
                peer.Closed += OnPeerClosed;
                AddPeer(peer);

                var ok = new Dictionary<string, object>
                {
                    { "type", "hello_ok" },
                    { "serverName", _settings.ServerName },
                    { "serverVersion", Protocol.Version },
                    { "port", _settings.Port },
                    { "token", issuedToken },
                    { "ble", _settings.BleEnabled },
                    { "autoClipboard", _settings.AutoClipboardSync },
                    { "apps", AppsPayload() },
                    { "hotkeys", HotkeysPayload() }
                };
                await peer.SendAsync(ok).ConfigureAwait(false);
                Log.Info("手机已连接: " + deviceName + " (" + remote + ", WiFi)");
                string clientVersion = Json.Str(hello, "appVersion");
                if (!string.IsNullOrEmpty(clientVersion) && clientVersion.Split('.').Length == 2)
                    clientVersion += ".0";
                if (!string.IsNullOrEmpty(clientVersion) && IsOlderVersion(clientVersion, Protocol.Version))
                {
                    try
                    {
                        await peer.SendAsync(new Dictionary<string, object>
                        {
                            { "type", "toast" },
                            { "text", "客户端仍是旧版本，请安装 " + Protocol.Version + " 的新版后再试" }
                        }).ConfigureAwait(false);
                    }
                    catch { }
                    Log.Warn("客户端版本较旧: " + clientVersion + "，请安装 " + Protocol.Version);
                }

                while (!token.IsCancellationRequested)
                {
                    var msg = await Protocol.ReadFrameAsync(peer.Stream, token).ConfigureAwait(false);
                    peer.LastSeenUtc = DateTime.UtcNow;
                    _pairs.Touch(deviceId, remote);
                    string type = Json.Str(msg, "type");
                    if (type == "file_begin")
                    {
                        await ReceiveFileAsync(peer, msg, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await HandleMessageAsync(peer, msg, token).ConfigureAwait(false);
                    }
                }
            }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Log.Warn("连接异常 (" + remote + "): " + ex.Message);
            }
            finally
            {
                if (peer != null)
                {
                    RemovePeer(peer);
                    try { peer.Close(); } catch { }
                    Log.Info("手机断开: " + peer.DeviceName + " (" + peer.Channel + ")");
                }
                else
                {
                    try { client.Close(); } catch { }
                }
            }
        }

        private static async Task SendHelloErrorAsync(Stream stream, string reason, string message, CancellationToken token)
        {
            try
            {
                var error = new Dictionary<string, object>
                {
                    { "type", "hello_err" },
                    { "reason", reason },
                    { "message", message }
                };
                await Protocol.WriteFrameAsync(stream, error, token).ConfigureAwait(false);
            }
            catch { }
        }

        private static bool IsValidDeviceId(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length < 4 || id.Length > 64) return false;
            foreach (char c in id)
            {
                if (!char.IsLetterOrDigit(c) && c != '-' && c != '_') return false;
            }
            return true;
        }

        internal async Task HandleMessageAsync(IPeer peer, Dictionary<string, object> msg, CancellationToken token)
        {
            peer.LastSeenUtc = DateTime.UtcNow;
            string type = Json.Str(msg, "type");
            string id = Json.Str(msg, "id");
            try
            {
                switch (type)
                {
                    case "ping":
                        await SendAsync(peer, new Dictionary<string, object>
                        {
                            { "type", "pong" },
                            { "t", Json.Long(msg, "t") }
                        }).ConfigureAwait(false);
                        break;

                    case "pong":
                        break;

                    case "clip_get":
                        {
                            string text = await _clipboard.GetTextAsync().ConfigureAwait(false);
                            if (text.Length > Protocol.MaxClipboardChars)
                            {
                                await AckAsync(peer, id, false, "剪贴板内容超过 2 MiB").ConfigureAwait(false);
                                break;
                            }
                            await SendAsync(peer, new Dictionary<string, object>
                            {
                                { "type", "clip" },
                                { "id", id },
                                { "text", text }
                            }).ConfigureAwait(false);
                            await AckAsync(peer, id, true, null).ConfigureAwait(false);
                            Log.Info("已向 " + peer.DeviceName + " 发送电脑剪贴板 (" + text.Length + " 字符)");
                            break;
                        }

                    case "clip_set":
                        {
                            string text = Json.Str(msg, "text");
                            if (text.Length > Protocol.MaxClipboardChars)
                            {
                                await AckAsync(peer, id, false, "剪贴板内容超过 2 MiB").ConfigureAwait(false);
                                break;
                            }
                            await _clipboard.SetTextAsync(text).ConfigureAwait(false);
                            await AckAsync(peer, id, true, null).ConfigureAwait(false);
                            RaiseClipboardFromPhone(text);
                            Log.Info("已接收手机剪贴板 (" + text.Length + " 字符)");
                            break;
                        }

                    case "clip_set_paste":
                        {
                            string text = Json.Str(msg, "text");
                            if (text.Length > Protocol.MaxClipboardChars)
                            {
                                await AckAsync(peer, id, false, "剪贴板内容超过 2 MiB").ConfigureAwait(false);
                                break;
                            }
                            await _clipboard.PasteTextAsync(text).ConfigureAwait(false);
                            await AckAsync(peer, id, true, null).ConfigureAwait(false);
                            RaiseClipboardFromPhone(text);
                            Log.Info("已把手机剪贴板粘贴到电脑当前窗口");
                            break;
                        }

                    case "clip_copy":
                        {
                            bool copied = await _clipboard.CopySelectionAsync().ConfigureAwait(false);
                            if (!copied)
                            {
                                await AckAsync(peer, id, false, "未能读取电脑选中内容（请先在电脑上选中文字）").ConfigureAwait(false);
                                break;
                            }
                            string text = await _clipboard.GetTextAsync().ConfigureAwait(false);
                            await SendAsync(peer, new Dictionary<string, object>
                            {
                                { "type", "clip" },
                                { "id", id },
                                { "text", text }
                            }).ConfigureAwait(false);
                            await AckAsync(peer, id, true, null).ConfigureAwait(false);
                            Log.Info("已复制电脑选中内容并发送 (" + text.Length + " 字符)");
                            break;
                        }

                    case "phone_text":
                        RaisePhoneText(Json.Str(msg, "text"));
                        break;

                    case "get_apps":
                        await SendAsync(peer, new Dictionary<string, object>
                        {
                            { "type", "apps" },
                            { "apps", AppsPayload() }
                        }).ConfigureAwait(false);
                        break;

                    case "run_hotkey":
                        {
                            string hotkeyId = Json.Str(msg, "hotkeyId");
                            if (string.IsNullOrWhiteSpace(hotkeyId)) hotkeyId = Json.Str(msg, "id");
                            bool accepted = HotkeyRequested != null && HotkeyRequested(hotkeyId);
                            if (!accepted) throw new InvalidOperationException("快捷键不存在或已禁用");
                            await AckAsync(peer, id, true, null).ConfigureAwait(false);
                            break;
                        }

                    case "action":
                        {
                            string action = Json.Str(msg, "action");
                            string arg = Json.Str(msg, "arg");
                            switch (action)
                            {
                                case "open_url":
                                    ActionExecutor.OpenUrl(arg);
                                    break;
                                case "open_app":
                                    ActionExecutor.OpenApp(arg);
                                    break;
                                case "open_app_label":
                                    ActionExecutor.OpenApp(ActionRunner.ResolveApp(arg, _settings));
                                    break;
                                case "hotkey":
                                    await _clipboard.SendKeysAsync(arg).ConfigureAwait(false);
                                    break;
                                case "system":
                                    ActionRunner.ExecuteSystem(arg);
                                    break;
                                case "window":
                                    ActionRunner.ExecuteWindow(arg);
                                    break;
                                case "set_text":
                                    if (arg.Length > Protocol.MaxClipboardChars)
                                        throw new InvalidOperationException("文本超过 2 MiB");
                                    await _clipboard.SetTextAsync(arg).ConfigureAwait(false);
                                    break;
                                case "paste_text":
                                    if (arg.Length > Protocol.MaxClipboardChars)
                                        throw new InvalidOperationException("文本超过 2 MiB");
                                    await _clipboard.PasteTextAsync(arg).ConfigureAwait(false);
                                    break;
                                case "enable_hotkey":
                                case "disable_hotkey":
                                case "toggle_hotkey":
                                case "notify":
                                    if (ActionCommandRequested == null || !ActionCommandRequested(action, arg))
                                        throw new InvalidOperationException("电脑端未启用该动作: " + action);
                                    break;
                                default:
                                    throw new InvalidOperationException("不支持的动作: " + action);
                            }
                            await AckAsync(peer, id, true, null).ConfigureAwait(false);
                            Log.Info("执行快捷动作: " + action + " " + Shorten(arg, 80));
                            break;
                        }

                    case "file_begin":
                        await AckAsync(peer, id, false, "此通道不支持文件").ConfigureAwait(false);
                        break;

                    case "hello":
                        await AckAsync(peer, id, false, "重复的 hello").ConfigureAwait(false);
                        break;

                    case "file_done":
                        {
                            string fileId = Json.Str(msg, "id");
                            TaskCompletionSource<bool> waiter;
                            if (!string.IsNullOrEmpty(fileId) && _fileAcks.TryRemove(fileId, out waiter))
                                waiter.TrySetResult(Json.Bool(msg, "ok", false));
                            break;
                        }

                    case "ack":
                    case "toast":
                        break;

                    default:
                        await AckAsync(peer, id, false, "未知消息: " + type).ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("处理消息 " + type + " 失败: " + ex.Message);
                try { await AckAsync(peer, id, false, ex.Message).ConfigureAwait(false); } catch { }
            }
        }

        private async Task ReceiveFileAsync(TcpPeer peer, Dictionary<string, object> msg, CancellationToken token)
        {
            string id = Json.Str(msg, "id");
            string name = Protocol.SafeFileName(Json.Str(msg, "name", "file"));
            long size = Json.Long(msg, "size", -1);
            if (size < 0 || size > 8L * 1024 * 1024 * 1024)
                throw new InvalidDataException("文件大小无效");

            string folder = _settings.ReceiveFolder;
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex)
            {
                string fallback = AppPaths.FindWritableReceiveFolder(folder);
                if (string.IsNullOrEmpty(fallback))
                {
                    await RejectFileAsync(peer, id, size, "接收文件夹不可写: " + ex.Message, token).ConfigureAwait(false);
                    return;
                }
                folder = fallback;
                _settings.ReceiveFolder = fallback;
                try
                {
                    Directory.CreateDirectory(folder);
                    Log.Warn("接收文件夹不可写，已改用 " + folder);
                }
                catch (Exception fallbackError)
                {
                    await RejectFileAsync(peer, id, size, "接收文件夹不可写: " + fallbackError.Message, token).ConfigureAwait(false);
                    return;
                }
            }
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder)));
                if (drive.AvailableFreeSpace < size + 8 * 1024 * 1024)
                {
                    await RejectFileAsync(peer, id, size, "磁盘空间不足", token).ConfigureAwait(false);
                    return;
                }
            }
            catch (ArgumentException) { }
            catch (IOException) { }
            catch { }

            string temp = Path.Combine(folder, ".desklink-" + Guid.NewGuid().ToString("N") + ".part");
            var info = new FileTransferInfo
            {
                Id = id,
                PeerName = peer.DeviceName,
                FileName = name,
                IsReceive = true,
                Total = size,
                UpdatedUtc = DateTime.UtcNow
            };
            RaiseTransfer(info);
            Log.Info("正在接收文件: " + name + " (" + Protocol.HumanSize(size) + ")");

            bool saved = false;
            long remaining = size;
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
                {
                    byte[] buffer = new byte[64 * 1024];
                    long lastReport = 0;
                    while (remaining > 0)
                    {
                        int want = (int)Math.Min(buffer.Length, remaining);
                        int read = await peer.Stream.ReadAsync(buffer, 0, want, token).ConfigureAwait(false);
                        if (read <= 0) throw new EndOfStreamException("文件传输中断");
                        await file.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                        peer.LastSeenUtc = DateTime.UtcNow;
                        remaining -= read;
                        info.Transferred = size - remaining;
                        info.UpdatedUtc = DateTime.UtcNow;
                        if (info.Transferred - lastReport > 256 * 1024 || remaining == 0)
                        {
                            lastReport = info.Transferred;
                            RaiseTransfer(info);
                        }
                    }
                }

                string finalPath = Protocol.UniquePath(folder, name);
                File.Move(temp, finalPath);
                saved = true;
                info.Path = finalPath;
                info.Done = true;
                info.UpdatedUtc = DateTime.UtcNow;
                RaiseTransfer(info);
                RaiseFileReceived(finalPath, peer.DeviceName);
                await SendAsync(peer, new Dictionary<string, object>
                {
                    { "type", "file_done" },
                    { "id", id },
                    { "ok", true },
                    { "path", finalPath }
                }).ConfigureAwait(false);
                Log.Info("文件已保存: " + finalPath + " (" + Protocol.HumanSize(size) + ")");
            }
            catch (Exception ex)
            {
                if (!saved)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                    info.Failed = true;
                    info.Error = ex.Message;
                    info.UpdatedUtc = DateTime.UtcNow;
                    RaiseTransfer(info);

                    // Keep the connection usable even if the disk write failed.
                    bool drained = true;
                    if (remaining > 0)
                    {
                        try { await DrainAsync(peer.Stream, remaining, token).ConfigureAwait(false); }
                        catch { drained = false; }
                    }
                    try
                    {
                        await SendAsync(peer, new Dictionary<string, object>
                        {
                            { "type", "file_done" },
                            { "id", id },
                            { "ok", false },
                            { "error", ex.Message }
                        }).ConfigureAwait(false);
                    }
                    catch { }
                    Log.Warn("文件接收失败，连接保持: " + ex.Message);
                    if (!drained) throw;
                }
                else
                {
                    // The file is safely on disk; failure to send the confirmation should not mark it failed.
                    Log.Warn("文件已保存，但发送完成确认失败: " + ex.Message);
                }
            }
        }

        private async Task RejectFileAsync(TcpPeer peer, string id, long size, string error, CancellationToken token)
        {
            try
            {
                await DrainAsync(peer.Stream, size, token).ConfigureAwait(false);
            }
            catch { }
            try
            {
                await SendAsync(peer, new Dictionary<string, object>
                {
                    { "type", "file_done" },
                    { "id", id },
                    { "ok", false },
                    { "error", error }
                }).ConfigureAwait(false);
            }
            catch { }
            Log.Warn("拒绝接收文件: " + error);
        }

        private static async Task DrainAsync(Stream stream, long count, CancellationToken token)
        {
            byte[] buffer = new byte[64 * 1024];
            long remaining = count;
            while (remaining > 0)
            {
                int want = (int)Math.Min(buffer.Length, remaining);
                int read = await stream.ReadAsync(buffer, 0, want, token).ConfigureAwait(false);
                if (read <= 0) throw new EndOfStreamException("文件传输中断");
                remaining -= read;
            }
        }

        public async Task SendFileToPrimaryAsync(string path)
        {
            var peer = PrimaryPeer;
            if (peer == null) throw new InvalidOperationException("没有已连接的手机");
            if (!peer.SupportsFiles) throw new InvalidOperationException("当前通道不支持文件传输");
            await SendFileAsync(peer, path).ConfigureAwait(false);
        }

        public async Task<int> SendFileToAllAsync(string path)
        {
            var peers = Peers.Where(p => p.SupportsFiles).ToList();
            if (peers.Count == 0) throw new InvalidOperationException("没有已连接的手机或网页端");
            int sent = 0;
            Exception firstError = null;
            foreach (var peer in peers)
            {
                try
                {
                    await SendFileAsync(peer, path).ConfigureAwait(false);
                    sent++;
                }
                catch (Exception ex)
                {
                    if (firstError == null) firstError = ex;
                    Log.Warn("发送到 " + peer.DeviceName + " 失败: " + ex.Message);
                }
            }
            if (sent == 0 && firstError != null) throw firstError;
            return sent;
        }

        public async Task SendFileAsync(IPeer peer, string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists) throw new FileNotFoundException("文件不存在", path);
            string id = "f-" + Guid.NewGuid().ToString("N");
            var info = new FileTransferInfo
            {
                Id = id,
                PeerName = peer.DeviceName,
                FileName = file.Name,
                Path = path,
                IsReceive = false,
                Total = file.Length,
                UpdatedUtc = DateTime.UtcNow
            };
            RaiseTransfer(info);
            Log.Info("正在发送文件: " + file.Name + " (" + Protocol.HumanSize(file.Length) + ")");
            var ack = new TaskCompletionSource<bool>();
            _fileAcks[id] = ack;
            try
            {
                var progress = new Progress<long>(sent =>
                {
                    info.Transferred = sent;
                    info.UpdatedUtc = DateTime.UtcNow;
                    RaiseTransfer(info);
                });
                await peer.SendFileAsync(path, id, progress, CancellationToken.None).ConfigureAwait(false);
                var completed = await Task.WhenAny(ack.Task, Task.Delay(20000)).ConfigureAwait(false);
                if (completed == ack.Task && !ack.Task.Result)
                    throw new IOException("手机保存文件失败");
                if (completed != ack.Task)
                {
                    TaskCompletionSource<bool> ignored;
                    _fileAcks.TryRemove(id, out ignored);
                    Log.Warn("文件已发送，但未收到手机保存确认（手机端可能是旧版本）: " + file.Name);
                }
                info.Transferred = info.Total;
                info.Done = true;
                info.UpdatedUtc = DateTime.UtcNow;
                RaiseTransfer(info);
                Log.Info("文件已发送: " + file.Name);
            }
            catch (Exception ex)
            {
                info.Failed = true;
                info.Error = ex.Message;
                info.UpdatedUtc = DateTime.UtcNow;
                RaiseTransfer(info);
                Log.Warn("发送文件失败: " + ex.Message);
                throw;
            }
            finally
            {
                TaskCompletionSource<bool> ignored;
                _fileAcks.TryRemove(id, out ignored);
            }
        }

        public void BroadcastClipboard(string text, bool includeBle)
        {
            var message = new Dictionary<string, object>
            {
                { "type", "clip_push" },
                { "text", text ?? string.Empty }
            };
            foreach (var peer in Peers)
            {
                if (!includeBle && peer.Channel == "BLE") continue;
                var ignored = Task.Run(async () =>
                {
                    try { await peer.SendAsync(message).ConfigureAwait(false); }
                    catch { }
                });
            }
        }

        public TimeSpan WebBlockRemaining
        {
            get
            {
                lock (_webBlockGate)
                {
                    var left = _webBlockedUntil - DateTime.UtcNow;
                    return left > TimeSpan.Zero ? left : TimeSpan.Zero;
                }
            }
        }

        public void ClearWebBlock()
        {
            lock (_webBlockGate) _webBlockedUntil = DateTime.MinValue;
            Log.Info("已解除网页端重连限制");
        }

        private bool IsWebBlocked(string deviceId)
        {
            // Blocking is global: every web tab is bridged from loopback, so a
            // client-controlled deviceId is not a meaningful key. After the user
            // disconnects the web console, no web client may reconnect until the
            // block expires or KeyDeck restarts.
            lock (_webBlockGate) return _webBlockedUntil > DateTime.UtcNow;
        }

        private void BlockWebDevice(string deviceId)
        {
            lock (_webBlockGate) _webBlockedUntil = DateTime.UtcNow.Add(WebBlockDuration);
            Log.Info("已断开网页端，并在 " + (int)WebBlockDuration.TotalMinutes + " 分钟内在服务层拒绝所有网页重连");
        }

        public void DisconnectPeer(string deviceId, bool notifyPhone)
        {
            var peer = Peers.FirstOrDefault(p => string.Equals(p.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (peer == null) return;
            if (peer.IsWeb) BlockWebDevice(peer.DeviceId);
            if (notifyPhone)
            {
                var ignored = Task.Run(async () =>
                {
                    try
                    {
                        await peer.SendAsync(new Dictionary<string, object>
                        {
                            { "type", "disconnect" },
                            { "reason", "电脑已断开连接，请手动重连" }
                        }).ConfigureAwait(false);
                    }
                    catch { }
                    try { peer.Close(); } catch { }
                });
            }
            else
            {
                try { peer.Close(); } catch { }
            }
        }

        public void BroadcastTextToPhone(string text)
        {
            var message = new Dictionary<string, object>
            {
                { "type", "text" },
                { "text", text ?? string.Empty }
            };
            foreach (var peer in Peers)
            {
                var ignored = Task.Run(async () =>
                {
                    try { await peer.SendAsync(message).ConfigureAwait(false); }
                    catch { }
                });
            }
        }

        public void RequestPhoneText()
        {
            var peer = PrimaryPeer;
            if (peer == null) throw new InvalidOperationException("没有已连接的手机");
            var ignored = Task.Run(async () =>
            {
                try
                {
                    await peer.SendAsync(new Dictionary<string, object>
                    {
                        { "type", "get_phone_text" }
                    }).ConfigureAwait(false);
                }
                catch { }
            });
        }

        public List<Dictionary<string, object>> HotkeysPayload()
        {
            return _settings.Hotkeys.Select(h => new Dictionary<string, object>
            {
                { "id", h.Id },
                { "label", h.Label },
                { "combo", h.Combo },
                { "enabled", h.Enabled },
                { "actions", h.Actions == null ? 0 : h.Actions.Count }
            }).ToList();
        }

        public List<Dictionary<string, object>> AppsPayload()
        {
            return _settings.Apps.Select(a => new Dictionary<string, object>
            {
                { "id", a.Id },
                { "label", a.Label },
                { "target", a.Target }
            }).ToList();
        }

        public void BroadcastApps()
        {
            var message = new Dictionary<string, object>
            {
                { "type", "apps" },
                { "apps", AppsPayload() }
            };
            foreach (var peer in Peers)
            {
                var ignored = Task.Run(async () =>
                {
                    try { await peer.SendAsync(message).ConfigureAwait(false); }
                    catch { }
                });
            }
        }

        public void BroadcastConfig()
        {
            var message = new Dictionary<string, object>
            {
                { "type", "config" },
                { "autoClipboard", _settings.AutoClipboardSync }
            };
            foreach (var peer in Peers)
            {
                var ignored = Task.Run(async () =>
                {
                    try { await peer.SendAsync(message).ConfigureAwait(false); }
                    catch { }
                });
            }
        }

        private void OnLocalClipboardChanged(string text)
        {
            if (!_settings.AutoClipboardSync) return;
            if (string.IsNullOrEmpty(text)) return;
            BroadcastClipboard(text, true);
        }

        private async Task HeartbeatLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(8000, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }

                foreach (var peer in Peers)
                {
                    if ((DateTime.UtcNow - peer.LastSeenUtc).TotalSeconds > 75)
                    {
                        Log.Warn("心跳超时，断开 " + peer.DeviceName);
                        try { peer.Close(); } catch { }
                        continue;
                    }
                    var ping = new Dictionary<string, object>
                    {
                        { "type", "ping" },
                        { "t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
                    };
                    var ignored = Task.Run(async () =>
                    {
                        try { await peer.SendAsync(ping).ConfigureAwait(false); }
                        catch { }
                    });
                }
            }
        }

        private void AddPeer(IPeer peer)
        {
            lock (_peerGate)
            {
                _peers.RemoveAll(p => p.Key == peer.Key);
                _peers.Add(peer);
            }
            RaisePeersChanged();
        }

        internal void AttachExternalPeer(IPeer peer)
        {
            peer.Closed += OnPeerClosed;
            AddPeer(peer);
            RaisePeersChanged();
        }

        private void OnPeerClosed(IPeer peer)
        {
            RemovePeer(peer);
        }

        internal void RemovePeer(IPeer peer)
        {
            bool removed;
            lock (_peerGate) removed = _peers.Remove(peer);
            if (removed) RaisePeersChanged();
        }

        internal async Task SendAsync(IPeer peer, object message)
        {
            await peer.SendAsync(message).ConfigureAwait(false);
        }

        private static async Task AckAsync(IPeer peer, string id, bool ok, string error)
        {
            if (string.IsNullOrEmpty(id)) return;
            var msg = new Dictionary<string, object>
            {
                { "type", "ack" },
                { "id", id },
                { "ok", ok }
            };
            if (!string.IsNullOrEmpty(error)) msg["error"] = error;
            await peer.SendAsync(msg).ConfigureAwait(false);
        }

        private void RaisePeersChanged()
        {
            var handler = PeersChanged;
            if (handler == null) return;
            try { handler(); } catch { }
        }

        private void RaiseTransfer(FileTransferInfo info)
        {
            var handler = TransferChanged;
            if (handler == null) return;
            try { handler(info); } catch { }
        }

        private void RaiseFileReceived(string path, string peer)
        {
            var handler = FileReceived;
            if (handler == null) return;
            try { handler(path, peer); } catch { }
        }

        private void RaiseClipboardFromPhone(string text)
        {
            var handler = ClipboardFromPhone;
            if (handler == null) return;
            try { handler(text); } catch { }
        }

        private void RaisePhoneText(string text)
        {
            var handler = PhoneTextReceived;
            if (handler == null) return;
            try { handler(text); } catch { }
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private const int MaxPairFailures = 8;
        private static readonly TimeSpan PairBlockDuration = TimeSpan.FromMinutes(2);

        private bool IsPairBlocked(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return false;
            lock (_pairAttemptGate)
            {
                PairAttempt attempt;
                if (!_pairAttempts.TryGetValue(ip, out attempt)) return false;
                return attempt.BlockedUntilUtc > DateTime.UtcNow;
            }
        }

        private void NotePairFailure(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return;
            lock (_pairAttemptGate)
            {
                if (_pairAttempts.Count > 512)
                {
                    var stale = _pairAttempts
                        .Where(kv => (DateTime.UtcNow - kv.Value.LastUtc).TotalMinutes > 30)
                        .Select(kv => kv.Key).ToList();
                    foreach (var key in stale) _pairAttempts.Remove(key);
                }
                PairAttempt attempt;
                if (!_pairAttempts.TryGetValue(ip, out attempt))
                {
                    attempt = new PairAttempt();
                    _pairAttempts[ip] = attempt;
                }
                attempt.Failures++;
                attempt.LastUtc = DateTime.UtcNow;
                if (attempt.Failures >= MaxPairFailures)
                {
                    attempt.BlockedUntilUtc = DateTime.UtcNow.Add(PairBlockDuration);
                    attempt.Failures = 0;
                    Log.Warn("配对失败次数过多，已暂时拒绝 " + ip + "（" + (int)PairBlockDuration.TotalMinutes + " 分钟）");
                }
            }
        }

        private void ClearPairFailures(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return;
            lock (_pairAttemptGate) _pairAttempts.Remove(ip);
        }

        private static bool IsOlderVersion(string clientVersion, string current)
        {
            Version a, b;
            if (Version.TryParse(clientVersion, out a) && Version.TryParse(current, out b))
                return a < b;
            return string.Compare(clientVersion, current, StringComparison.OrdinalIgnoreCase) < 0;
        }

        private static string Shorten(string text, int max)
        {
            if (text == null) return string.Empty;
            text = text.Replace("\r", " ").Replace("\n", " ");
            return text.Length <= max ? text : text.Substring(0, max) + "...";
        }


        private static bool IsVirtualAdapter(NetworkInterface nic)
        {
            string text = ((nic.Name ?? "") + " " + (nic.Description ?? "")).ToLowerInvariant();
            string[] words = { "vmware", "virtualbox", "vbox", "hyper-v", "vethernet", "docker",
                "wsl", "loopback", "tunnel", "wireguard", "tailscale", "zerotier", "vpn",
                "radmin", "hamachi", "bluetooth", "npcap", "tap-" };
            foreach (string word in words)
                if (text.Contains(word)) return true;
            return false;
        }

        private static bool HasGateway(NetworkInterface nic)
        {
            try
            {
                return nic.GetIPProperties().GatewayAddresses.Any(g =>
                    g.Address != null &&
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any));
            }
            catch { return false; }
        }

        public static List<string> LocalIPv4Addresses()
        {
            var result = new List<string>();
            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up)
                    .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .Where(n => !IsVirtualAdapter(n))
                    .ToList();
                // Prefer adapters that actually have a default gateway. Virtual
                // host-only adapters usually have an IP but no gateway, and are
                // the main reason the link page showed unreachable addresses.
                var routed = nics.Where(HasGateway).ToList();
                if (routed.Count > 0) nics = routed;
                nics = nics
                    .OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 :
                                  n.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 1 : 2)
                    .ToList();
                foreach (var nic in nics)
                {
                    foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(addr.Address))
                        {
                            string value = addr.Address.ToString();
                            if (value.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                            if (!result.Contains(value)) result.Add(value);
                        }
                    }
                }
            }
            catch { }
            return result;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            _clipboard.LocalClipboardChanged -= OnLocalClipboardChanged;
        }
    }
}
