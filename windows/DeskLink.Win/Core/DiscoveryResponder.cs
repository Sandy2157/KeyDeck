using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DeskLink.Core
{
    internal sealed class DiscoveryResponder : IDisposable
    {
        private readonly AppSettings _settings;
        private readonly object _gate = new object();
        private UdpClient _udp;
        private CancellationTokenSource _cts;
        private Task _receiveTask;
        private Task _announceTask;

        public DiscoveryResponder(AppSettings settings)
        {
            _settings = settings;
        }

        public bool IsRunning { get; private set; }

        public void Start()
        {
            if (IsRunning) return;
            try
            {
                _udp = new UdpClient();
                _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udp.Client.EnableBroadcast = true;
                _udp.Client.Bind(new IPEndPoint(IPAddress.Any, Protocol.DiscoveryPort));
                _cts = new CancellationTokenSource();
                IsRunning = true;
                _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
                _announceTask = Task.Run(() => AnnounceLoopAsync(_cts.Token));
                Log.Info("局域网发现已启动 (UDP " + Protocol.DiscoveryPort + ")");
            }
            catch (Exception ex)
            {
                IsRunning = false;
                Log.Warn("局域网发现启动失败: " + ex.Message);
                try { if (_udp != null) _udp.Close(); } catch { }
                _udp = null;
            }
        }

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;
            try { if (_cts != null) _cts.Cancel(); } catch { }
            try { if (_udp != null) _udp.Close(); } catch { }
            try { if (_receiveTask != null) _receiveTask.Wait(1000); } catch { }
            try { if (_announceTask != null) _announceTask.Wait(1000); } catch { }
            _udp = null;
            _cts = null;
        }

        private async Task ReceiveLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var result = await _udp.ReceiveAsync().ConfigureAwait(false);
                    byte[] data = result.Buffer;
                    if (data == null || data.Length == 0) continue;
                    string text = Encoding.ASCII.GetString(data).Trim();
                    if (!text.StartsWith(Protocol.DiscoveryProbe, StringComparison.Ordinal)) continue;
                    byte[] reply = BuildReply();
                    try
                    {
                        await _udp.SendAsync(reply, reply.Length, result.RemoteEndPoint).ConfigureAwait(false);
                    }
                    catch { }
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException ex)
                {
                    if (token.IsCancellationRequested) break;
                    Log.Warn("发现服务异常: " + ex.Message);
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    Log.Warn("发现服务异常: " + ex.Message);
                }
            }
        }

        private async Task AnnounceLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    byte[] reply = BuildReply();
                    var target = new IPEndPoint(IPAddress.Broadcast, Protocol.DiscoveryPort);
                    try { await _udp.SendAsync(reply, reply.Length, target).ConfigureAwait(false); } catch { }
                }
                catch { }
                try { await Task.Delay(3000, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        private byte[] BuildReply()
        {
            var obj = new
            {
                magic = "DESKLINK",
                name = _settings.ServerName,
                host = "auto",
                port = _settings.Port,
                pairing = _settings.RequirePairing,
                version = Protocol.Version,
                platform = "windows"
            };
            return Encoding.UTF8.GetBytes(Json.Serialize(obj));
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
