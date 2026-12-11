using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace DeskLink.Core
{
    internal interface IPeer
    {
        string Key { get; }
        string DeviceId { get; }
        string DeviceName { get; }
        string Channel { get; }
        string Address { get; }
        bool SupportsFiles { get; }
        bool IsWeb { get; }
        DateTime ConnectedUtc { get; }
        DateTime LastSeenUtc { get; set; }
        Task SendAsync(object message);
        Task SendFileAsync(string path, string transferId, IProgress<long> progress, CancellationToken token);
        void Close();
        event Action<IPeer> Closed;
    }

    internal sealed class TcpPeer : IPeer
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private int _closed;

        public TcpPeer(TcpClient client, string deviceId, string deviceName, string address)
        {
            _client = client;
            _stream = client.GetStream();
            DeviceId = deviceId;
            DeviceName = deviceName;
            Address = address;
            ConnectedUtc = DateTime.UtcNow;
            LastSeenUtc = ConnectedUtc;
        }

        public string Key { get { return "tcp:" + DeviceId; } }
        public string DeviceId { get; private set; }
        public string DeviceName { get; set; }
        public string Channel { get { return "WiFi"; } }
        public string Address { get; private set; }
        public bool SupportsFiles { get { return true; } }
        public bool IsWeb { get; set; }
        public DateTime ConnectedUtc { get; private set; }
        public DateTime LastSeenUtc { get; set; }
        public event Action<IPeer> Closed;

        public NetworkStream Stream { get { return _stream; } }
        public TcpClient Client { get { return _client; } }

        public async Task SendAsync(object message)
        {
            if (_closed != 0) throw new IOException("连接已关闭");
            await _sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_closed != 0) throw new IOException("连接已关闭");
                await Protocol.WriteFrameAsync(_stream, message, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task SendFileAsync(string path, string transferId, IProgress<long> progress, CancellationToken token)
        {
            if (_closed != 0) throw new IOException("连接已关闭");
            var info = new FileInfo(path);
            if (!info.Exists) throw new FileNotFoundException("文件不存在", path);
            await _sendLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var begin = new System.Collections.Generic.Dictionary<string, object>
                {
                    { "type", "file_begin" },
                    { "id", transferId },
                    { "name", info.Name },
                    { "size", info.Length },
                    { "mime", MimeType(info.Extension) }
                };
                await Protocol.WriteFrameAsync(_stream, begin, token).ConfigureAwait(false);

                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true))
                {
                    byte[] buffer = new byte[64 * 1024];
                    long sent = 0;
                    int read;
                    while ((read = await file.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                    {
                        await _stream.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                        sent += read;
                        if (progress != null) progress.Report(sent);
                    }
                    await _stream.FlushAsync(token).ConfigureAwait(false);
                    if (sent != info.Length)
                        throw new IOException("文件在发送过程中被修改（声明 " + info.Length + " 字节，实际 " + sent + " 字节）");
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private static string MimeType(string extension)
        {
            switch ((extension ?? string.Empty).ToLowerInvariant())
            {
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".gif": return "image/gif";
                case ".webp": return "image/webp";
                case ".mp4": return "video/mp4";
                case ".mp3": return "audio/mpeg";
                case ".pdf": return "application/pdf";
                case ".zip": return "application/zip";
                case ".txt": return "text/plain";
                default: return "application/octet-stream";
            }
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { _client.Close(); } catch { }
            var handler = Closed;
            if (handler != null)
            {
                try { handler(this); } catch { }
            }
        }
    }
}
