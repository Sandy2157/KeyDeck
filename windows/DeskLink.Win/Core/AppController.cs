using System;
using System.IO;
using System.Text;

namespace DeskLink.Core
{
    internal sealed class AppController : IDisposable
    {
        private readonly object _logGate = new object();
        private bool _started;
        private bool _disposed;

        public AppSettings Settings { get; private set; }
        public PairStore Pairs { get; private set; }
        public ClipboardManager Clipboard { get; private set; }
        public LinkServer Server { get; private set; }
        public DiscoveryResponder Discovery { get; private set; }
        public BleCentral Ble { get; private set; }
        public ApkShareServer ApkShare { get; private set; }
        public WebRemoteServer WebRemote { get; private set; }

        public event Action<string> LogReceived;
        public event Action PeersChanged;
        public event Action<FileTransferInfo> TransferChanged;
        public event Action<string, string> FileReceived;
        public event Action<string> ClipboardFromPhone;
        public event Action<string> PhoneTextReceived;
        public event Func<string, bool> HotkeyRequested;
        public event Func<string, string, bool> ActionCommandRequested;

        public AppController(AppSettings settings)
        {
            Settings = settings;
            Pairs = new PairStore();
            Log.Message += OnLog;
            Log.Info("KeyDeck " + Protocol.Version + " 启动");
        }

        public bool IsRunning { get { return _started; } }

        public void Start()
        {
            if (_started) return;
            Settings.EnsureReceiveFolder();
            // Never reuse the pairing code from a previous run; already paired
            // phones keep their tokens, only a new first-time pair needs this code.
            Settings.PairCode = AppSettings.NewPairCode();
            Settings.Save();
            try
            {
                Directory.CreateDirectory(Settings.ReceiveFolder);
            }
            catch (Exception ex)
            {
                Log.Warn("接收文件夹当前不可写，文件接收可能失败: " + ex.Message);
            }
            // Clipboard/keystroke service is local; keep it alive across network
            // stop/start so hotkeys and the 互联 page buttons keep working.
            if (Clipboard == null) Clipboard = new ClipboardManager();
            _started = true;
            if (Settings.ShowLinkPage) StartNetwork();
            else Log.Info("互联页已隐藏：不启动 TCP/UDP/HTTP/BLE，仅运行本地快捷键");
        }

        public void StartNetwork()
        {
            if (!_started || Server != null) return;
            try
            {
                Server = new LinkServer(Settings, Pairs, Clipboard);
                Server.PeersChanged += OnPeersChanged;
                Server.TransferChanged += OnTransferChanged;
                Server.FileReceived += OnFileReceived;
                Server.ClipboardFromPhone += OnClipboardFromPhone;
                Server.PhoneTextReceived += OnPhoneTextReceived;
                Server.HotkeyRequested = id => HotkeyRequested != null && HotkeyRequested(id);
                Server.ActionCommandRequested = (type, arg) => ActionCommandRequested != null && ActionCommandRequested(type, arg);
                Server.Start();
                Discovery = new DiscoveryResponder(Settings);
                Discovery.Start();
                ApkShare = new ApkShareServer();
                ApkShare.Start();
                WebRemote = new WebRemoteServer(Settings);
                WebRemote.TextFromWeb = text =>
                {
                    try
                    {
                        if (Clipboard != null)
                        {
                            var ignored = Clipboard.SetTextAsync(text);
                        }
                    }
                    catch { }
                };
                WebRemote.Start();
                if (Settings.BleEnabled)
                {
                    Ble = new BleCentral(Server, Pairs, Settings);
                    try { Ble.Start(); }
                    catch (Exception ex) { Log.Warn("BLE 初始化失败: " + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("互联服务启动失败: " + ex.Message);
                StopNetwork();
            }
        }

        public void StopNetwork()
        {
            try { if (Ble != null) Ble.Dispose(); } catch { }
            try { if (WebRemote != null) WebRemote.Dispose(); } catch { }
            try { if (ApkShare != null) ApkShare.Dispose(); } catch { }
            try { if (Discovery != null) Discovery.Dispose(); } catch { }
            try { if (Server != null) Server.Dispose(); } catch { }
            Ble = null;
            ApkShare = null;
            WebRemote = null;
            Discovery = null;
            Server = null;
        }

        public void ApplyNetworkSetting()
        {
            if (!_started) return;
            if (Settings.ShowLinkPage)
            {
                if (Server == null) StartNetwork();
                else { try { Server.BroadcastConfig(); } catch { } }
            }
            else if (Server != null)
            {
                Log.Info("已关闭互联监听（显示互联页未勾选）");
                StopNetwork();
            }
        }

        public void Stop()
        {
            if (!_started) return;
            _started = false;
            StopNetwork();
            Log.Info("KeyDeck 已停止");
        }

        public void Restart()
        {
            Stop();
            Start();
        }

        public string PairCode
        {
            get { return Settings.PairCode; }
        }

        public void ResetPairing()
        {
            Pairs.Clear();
            if (Server != null)
            {
                foreach (var peer in Server.Peers)
                {
                    try { peer.Close(); } catch { }
                }
            }
            Settings.PairCode = AppSettings.NewPairCode();
            Settings.Save();
            // Invalidate web console sessions as well, otherwise a logged-in
            // browser would stay authenticated after a pairing reset.
            WebSessions.Clear();
            if (Server != null) Server.ClearWebBlock();
            Log.Info("已重置配对码并清空全部配对设备（网页会话已失效）");
        }

        public void RotatePairCode()
        {
            Settings.PairCode = AppSettings.NewPairCode();
            Settings.Save();
            Log.Info("已更换配对码");
        }

        public void SaveSettings()
        {
            Settings.Normalize();
            Settings.Save();
            ApplyStartupSetting();
            ApplyNetworkSetting();
            try { if (Server != null) Server.BroadcastConfig(); } catch { }
        }

        public void NotifyAppsChanged()
        {
            Settings.Save();
            try { if (Server != null) Server.BroadcastApps(); } catch { }
        }

        public void RestartBle()
        {
            if (!_started || Server == null) return;
            try { if (Ble != null) Ble.Dispose(); } catch { }
            Ble = null;
            if (!Settings.BleEnabled) return;
            try
            {
                Ble = new BleCentral(Server, Pairs, Settings);
                Ble.Start();
            }
            catch (Exception ex)
            {
                Log.Warn("BLE 重启失败: " + ex.Message);
            }
        }

        public void ApplyStartupSetting()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;
                    if (Settings.RunAtStartup)
                        key.SetValue("KeyDeck", "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --minimized");
                    else
                        key.DeleteValue("KeyDeck", false);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("设置开机启动失败: " + ex.Message);
            }
        }

        public async System.Threading.Tasks.Task SendClipboardToPhoneAsync(string text)
        {
            if (Server == null) return;
            Server.BroadcastClipboard(text, true);
            Log.Info("已把电脑剪贴板发送到手机 (" + (text == null ? 0 : text.Length) + " 字符)");
            await System.Threading.Tasks.Task.FromResult(0);
        }

        private void OnLog(string line)
        {
            var handler = LogReceived;
            if (handler != null)
            {
                try { handler(line); } catch { }
            }
            try
            {
                lock (_logGate)
                {
                    string path = AppPaths.File("desklink.log");
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > 1024 * 1024)
                    {
                        string old = path + ".1";
                        try { if (File.Exists(old)) File.Delete(old); File.Move(path, old); } catch { }
                    }
                    File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch { }
        }

        private void OnPeersChanged()
        {
            try { if (Ble != null) Ble.RefreshWifiState(); } catch { }
            var handler = PeersChanged;
            if (handler != null) { try { handler(); } catch { } }
        }

        private void OnTransferChanged(FileTransferInfo info)
        {
            var handler = TransferChanged;
            if (handler != null) { try { handler(info); } catch { } }
        }

        private void OnFileReceived(string path, string peer)
        {
            var handler = FileReceived;
            if (handler != null) { try { handler(path, peer); } catch { } }
        }

        private void OnClipboardFromPhone(string text)
        {
            var handler = ClipboardFromPhone;
            if (handler != null) { try { handler(text); } catch { } }
        }

        private void OnPhoneTextReceived(string text)
        {
            var handler = PhoneTextReceived;
            if (handler != null) { try { handler(text); } catch { } }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            try { if (Clipboard != null) Clipboard.Dispose(); } catch { }
            Clipboard = null;
            Log.Message -= OnLog;
        }
    }
}
