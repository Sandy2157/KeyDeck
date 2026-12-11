using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace DeskLink.Core
{
    /// <summary>
    /// Windows 作为 BLE central，Android 作为 peripheral。
    /// BLE 只承载剪贴板/动作等小消息，文件永远走 WiFi。
    /// </summary>
    internal sealed class BleCentral : IDisposable
    {
        public static readonly Guid ServiceUuid = new Guid("6d5f0001-2f6a-4b8e-9f30-6c1d2a7b8c90");
        public static readonly Guid RxUuid = new Guid("6d5f0002-2f6a-4b8e-9f30-6c1d2a7b8c90");
        public static readonly Guid TxUuid = new Guid("6d5f0003-2f6a-4b8e-9f30-6c1d2a7b8c90");

        private readonly LinkServer _server;
        private readonly PairStore _pairs;
        private readonly AppSettings _settings;
        private readonly object _gate = new object();
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly Dictionary<ulong, DateTime> _attempts = new Dictionary<ulong, DateTime>();
        private BluetoothLEAdvertisementWatcher _watcher;
        private BluetoothLEDevice _device;
        private GattDeviceService _service;
        private GattCharacteristic _rx;
        private GattCharacteristic _tx;
        private GattSession _session;
        private BlePeer _peer;
        private string _connectedDeviceId;
        private string _connectedDeviceName;
        private MemoryStream _receiveBuffer;
        private int _connecting;
        private bool _running;
        private bool _disposed;
        private int _chunkSize = 180;
        private DateTime _lastUnpairedLog = DateTime.MinValue;

        public BleCentral(LinkServer server, PairStore pairs, AppSettings settings)
        {
            _server = server;
            _pairs = pairs;
            _settings = settings;
        }

        public bool IsConnected { get { return _peer != null; } }
        public string PeerName { get { var p = _peer; return p == null ? null : p.DeviceName; } }

        public void Start()
        {
            if (_running || _disposed) return;
            if (!_settings.BleEnabled)
            {
                Log.Info("BLE 备用通道已在设置中关闭");
                return;
            }
            try
            {
                _receiveBuffer = new MemoryStream();
                _watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Active
                };
                _watcher.AdvertisementFilter.Advertisement.ServiceUuids.Add(ServiceUuid);
                _watcher.Received += OnAdvertisementReceived;
                _watcher.Stopped += OnWatcherStopped;
                _watcher.Start();
                _running = true;
                Log.Info("BLE 备用通道已启动（扫描 Android 广播）");
            }
            catch (Exception ex)
            {
                _running = false;
                Log.Warn("BLE 启动失败（电脑可能没有蓝牙适配器）: " + ex.Message);
                CleanupWatcher();
            }
        }

        public void Stop()
        {
            _running = false;
            CleanupWatcher();
            Disconnect();
            Log.Info("BLE 备用通道已停止");
        }

        public void RefreshWifiState()
        {
            if (_server.HasTcpPeer && IsConnected)
            {
                Log.Info("WiFi 已连接，关闭 BLE 备用通道");
                Disconnect();
            }
        }

        private void CleanupWatcher()
        {
            try
            {
                if (_watcher != null)
                {
                    _watcher.Received -= OnAdvertisementReceived;
                    _watcher.Stopped -= OnWatcherStopped;
                    _watcher.Stop();
                }
            }
            catch { }
            _watcher = null;
        }

        private void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
        {
            if (!_running || _disposed) return;
            Log.Warn("BLE 扫描停止: " + args.Error);
            Task.Delay(3000).ContinueWith(_ =>
            {
                if (_running && !_disposed)
                {
                    try { _watcher.Start(); }
                    catch { }
                }
            });
        }

        private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            if (!_running || _disposed) return;
            try
            {
                if (_server.HasTcpPeer) return;
                string name = args.Advertisement.LocalName;
                string deviceId = null;
                foreach (var manufacturer in args.Advertisement.ManufacturerData)
                {
                    if (manufacturer.CompanyId != 0xFFFF || manufacturer.Data == null) continue;
                    try
                    {
                        using (var reader = DataReader.FromBuffer(manufacturer.Data))
                        {
                            byte[] bytes = new byte[reader.UnconsumedBufferLength];
                            reader.ReadBytes(bytes);
                            deviceId = Encoding.ASCII.GetString(bytes).Trim();
                        }
                    }
                    catch { }
                    if (!string.IsNullOrEmpty(deviceId)) break;
                }
                if (string.IsNullOrEmpty(deviceId) && !string.IsNullOrEmpty(name) &&
                    (name.StartsWith("KeyDeck-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("DeskLink-", StringComparison.OrdinalIgnoreCase)))
                {
                    deviceId = name.Substring(name.IndexOf('-') + 1).Trim();
                }
                if (string.IsNullOrEmpty(deviceId)) return;
                if (string.IsNullOrEmpty(name)) name = "KeyDeck-" + deviceId;
                var stored = _pairs.Get(deviceId);
                if (stored == null)
                {
                    if ((DateTime.UtcNow - _lastUnpairedLog).TotalSeconds > 30)
                    {
                        _lastUnpairedLog = DateTime.UtcNow;
                        Log.Info("发现未配对的 BLE 设备 " + name + "，请先用 WiFi 完成配对");
                    }
                    return;
                }

                DateTime last;
                if (_attempts.TryGetValue(args.BluetoothAddress, out last) &&
                    (DateTime.UtcNow - last).TotalSeconds < 12) return;
                _attempts[args.BluetoothAddress] = DateTime.UtcNow;

                if (Interlocked.CompareExchange(ref _connecting, 1, 0) != 0) return;
                var ignored = ConnectAsync(args.BluetoothAddress, name, stored);
            }
            catch (Exception ex)
            {
                Log.Warn("处理 BLE 广播失败: " + ex.Message);
            }
        }

        private async Task ConnectAsync(ulong address, string name, PairedDevice stored)
        {
            try
            {
                _watcher.Stop();
                Log.Info("正在通过 BLE 连接 " + name + "...");
                var device = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask().ConfigureAwait(false);
                if (device == null) throw new InvalidOperationException("无法打开 BLE 设备");

                var services = await device.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Uncached).AsTask().ConfigureAwait(false);
                if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0)
                    throw new InvalidOperationException("找不到 DeskLink BLE 服务 (" + services.Status + ")");
                var service = services.Services[0];

                var rxResult = await service.GetCharacteristicsForUuidAsync(RxUuid, BluetoothCacheMode.Uncached).AsTask().ConfigureAwait(false);
                if (rxResult.Status != GattCommunicationStatus.Success || rxResult.Characteristics.Count == 0)
                    throw new InvalidOperationException("找不到 BLE RX 特征");
                var rx = rxResult.Characteristics[0];

                var txResult = await service.GetCharacteristicsForUuidAsync(TxUuid, BluetoothCacheMode.Uncached).AsTask().ConfigureAwait(false);
                if (txResult.Status != GattCommunicationStatus.Success || txResult.Characteristics.Count == 0)
                    throw new InvalidOperationException("找不到 BLE TX 特征");
                var tx = txResult.Characteristics[0];

                GattSession session = null;
                try
                {
                    session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask().ConfigureAwait(false);
                    if (session != null)
                    {
                        session.MaintainConnection = true;
                        int pdu = session.MaxPduSize;
                        if (pdu > 23) _chunkSize = Math.Min(180, Math.Max(20, pdu - 3));
                    }
                }
                catch { }

                var status = await tx.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask().ConfigureAwait(false);
                if (status != GattCommunicationStatus.Success)
                {
                    if (session != null) session.Dispose();
                    throw new InvalidOperationException("无法订阅 BLE 通知 (" + status + ")");
                }

                lock (_gate)
                {
                    _device = device;
                    _service = service;
                    _rx = rx;
                    _tx = tx;
                    _session = session;
                    _connectedDeviceId = stored.DeviceId;
                    _connectedDeviceName = name;
                    _receiveBuffer = new MemoryStream();
                }
                tx.ValueChanged += OnValueChanged;

                var hello = new Dictionary<string, object>
                {
                    { "type", "ble_hello" },
                    { "deviceId", stored.DeviceId },
                    { "token", stored.Token }
                };
                await SendRawJsonAsync(Json.Serialize(hello)).ConfigureAwait(false);
                Log.Info("BLE 已连接，正在鉴权...");
            }
            catch (Exception ex)
            {
                Log.Warn("BLE 连接失败: " + ex.Message);
                Disconnect();
            }
            finally
            {
                Interlocked.Exchange(ref _connecting, 0);
                if (_running && !_server.HasTcpPeer && !IsConnected)
                {
                    try { if (_watcher != null) _watcher.Start(); } catch { }
                }
            }
        }

        private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            try
            {
                byte[] bytes;
                using (var reader = DataReader.FromBuffer(args.CharacteristicValue))
                {
                    bytes = new byte[reader.UnconsumedBufferLength];
                    reader.ReadBytes(bytes);
                }
                if (bytes.Length == 0) return;

                MemoryStream buffer;
                lock (_gate)
                {
                    if (_receiveBuffer == null) _receiveBuffer = new MemoryStream();
                    buffer = _receiveBuffer;
                }

                int type = bytes[0];
                lock (buffer)
                {
                    if (type == 0x01 || type == 0x04)
                    {
                        buffer.SetLength(0);
                        buffer.Position = 0;
                    }
                    if (bytes.Length > 1) buffer.Write(bytes, 1, bytes.Length - 1);
                    if (type == 0x03 || type == 0x04)
                    {
                        byte[] payload = buffer.ToArray();
                        buffer.SetLength(0);
                        buffer.Position = 0;
                        ProcessPayload(payload);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("BLE 接收失败: " + ex.Message);
            }
        }

        private void ProcessPayload(byte[] payload)
        {
            string text = Encoding.UTF8.GetString(payload);
            foreach (var line in text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var msg = Json.ParseObject(line.Trim());
                    if (msg == null) continue;
                    string type = Json.Str(msg, "type");
                    if (type == "ble_ok")
                    {
                        if (_peer == null)
                        {
                            string deviceId = _connectedDeviceId;
                            string deviceName = string.IsNullOrEmpty(_connectedDeviceName) ? "Android" : _connectedDeviceName;
                            var newPeer = new BlePeer(this, deviceId, deviceName);
                            newPeer.DeviceName = Json.Str(msg, "deviceName", newPeer.DeviceName);
                            _peer = newPeer;
                            _server.AttachExternalPeer(newPeer);
                            Log.Info("BLE 备用通道已连接: " + newPeer.DeviceName);
                        }
                        continue;
                    }
                    if (type == "ble_err")
                    {
                        Log.Warn("BLE 鉴权失败: " + Json.Str(msg, "reason"));
                        Disconnect();
                        continue;
                    }
                    var peer = _peer;
                    if (peer == null) continue;
                    var ignored = _server.HandleMessageAsync(peer, msg, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Log.Warn("BLE 消息处理失败: " + ex.Message);
                }
            }
        }

        internal async Task SendJsonAsync(string json)
        {
            await SendRawJsonAsync(json).ConfigureAwait(false);
        }

        private async Task SendRawJsonAsync(string json)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json + "\n");
            await _sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                try
                {
                    await SendChunkedAsync(payload, _chunkSize).ConfigureAwait(false);
                }
                catch
                {
                    await SendChunkedAsync(payload, 20).ConfigureAwait(false);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private async Task SendChunkedAsync(byte[] payload, int chunkSize)
        {
            GattCharacteristic tx;
            lock (_gate) tx = _tx;
            if (tx == null) throw new IOException("BLE 未连接");
            if (chunkSize < 2) chunkSize = 20;

            int offset = 0;
            bool first = true;
            while (offset < payload.Length)
            {
                int count = Math.Min(chunkSize, payload.Length - offset);
                bool last = offset + count >= payload.Length;
                byte type = first && last ? (byte)0x04 : first ? (byte)0x01 : last ? (byte)0x03 : (byte)0x02;
                byte[] packet = new byte[count + 1];
                packet[0] = type;
                System.Buffer.BlockCopy(payload, offset, packet, 1, count);

                var writer = new DataWriter();
                writer.WriteBytes(packet);
                var buffer = writer.DetachBuffer();
                var result = await tx.WriteValueWithResultAsync(buffer, GattWriteOption.WriteWithResponse).AsTask().ConfigureAwait(false);
                if (result.Status != GattCommunicationStatus.Success)
                    throw new IOException("BLE 写入失败: " + result.Status);

                offset += count;
                first = false;
            }
        }

        public void Disconnect()
        {
            BlePeer peer;
            GattCharacteristic tx;
            lock (_gate)
            {
                peer = _peer;
                _peer = null;
                tx = _tx;
                _rx = null;
                _tx = null;
            }

            try { if (tx != null) tx.ValueChanged -= OnValueChanged; } catch { }
            try
            {
                if (tx != null)
                {
                    var ignored = tx.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.None);
                }
            }
            catch { }
            try { if (_session != null) _session.Dispose(); } catch { }
            try { if (_service != null) _service.Dispose(); } catch { }
            try { if (_device != null) _device.Dispose(); } catch { }
            _session = null;
            _service = null;
            _device = null;
            _receiveBuffer = null;

            if (peer != null)
            {
                try { _server.RemovePeer(peer); } catch { }
                peer.RaiseClosed();
                Log.Info("BLE 通道已断开");
            }
            if (_running && !_server.HasTcpPeer)
            {
                try { if (_watcher != null) _watcher.Start(); } catch { }
            }
        }

        public void Close()
        {
            Disconnect();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            _sendLock.Dispose();
        }
    }

    internal sealed class BlePeer : IPeer
    {
        private readonly BleCentral _owner;
        private int _closed;

        public BlePeer(BleCentral owner, string deviceId, string deviceName)
        {
            _owner = owner;
            DeviceId = deviceId;
            DeviceName = deviceName;
            ConnectedUtc = DateTime.UtcNow;
            LastSeenUtc = ConnectedUtc;
        }

        public string Key { get { return "ble:" + DeviceId; } }
        public string DeviceId { get; private set; }
        public string DeviceName { get; set; }
        public string Channel { get { return "BLE"; } }
        public string Address { get { return "BLE"; } }
        public bool SupportsFiles { get { return false; } }
        public bool IsWeb { get { return false; } }
        public DateTime ConnectedUtc { get; private set; }
        public DateTime LastSeenUtc { get; set; }
        public event Action<IPeer> Closed;

        public Task SendAsync(object message)
        {
            if (_closed != 0) throw new IOException("BLE 已断开");
            return _owner.SendJsonAsync(Json.Serialize(message));
        }

        public Task SendFileAsync(string path, string transferId, IProgress<long> progress, CancellationToken token)
        {
            throw new NotSupportedException("BLE 不传输文件，请连接 WiFi");
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _owner.Close();
        }

        internal void RaiseClosed()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            var handler = Closed;
            if (handler != null)
            {
                try { handler(this); } catch { }
            }
        }
    }
}
