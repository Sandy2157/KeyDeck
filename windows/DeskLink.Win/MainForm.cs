using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using DeskLink.Core;

namespace DeskLink
{
    internal sealed class MainForm : Form
    {
        private static readonly Color Bg = Color.FromArgb(244, 247, 252);
        private static readonly Color CardBg = Color.White;
        private static readonly Color TextColor = Color.FromArgb(15, 23, 42);
        private static readonly Color Muted = Color.FromArgb(100, 116, 139);
        private static readonly Color Accent = Color.FromArgb(37, 99, 235);
        private static readonly Color Green = Color.FromArgb(22, 163, 74);
        private static readonly Color Red = Color.FromArgb(220, 38, 38);
        private static readonly Color Line = Theme.ChromeBorder;

        private readonly AppController _controller;
        private readonly bool _startMinimized;
        private readonly Timer _refresh;
        private readonly List<Button> _navButtons = new List<Button>();
        private readonly List<Panel> _pages = new List<Panel>();
        private readonly List<Panel> _chromePanels = new List<Panel>();
        private Timer _pairRotateTimer;
        private bool _updateBusy;
        private Timer _resizeRepaintTimer;
        private string _pairQrPayload;
        private List<string> _ipCache;
        private DateTime _ipCacheUtc = DateTime.MinValue;
        private Font _navFontNormal;
        private Font _navFontBold;

        private Label _statusDot;
        private Label _statusText;
        private Label _headerPeerCount;
        private Label _serviceStatus;
        private Label _pairCodeLabel;
        private PictureBox _pairQr;
        private ComboBox _pairMode;
        private Label _ipLabel;
        private Label _installLabel;
        private Label _bottomLeft;
        private Label _bottomRight;
        private Label _transferText;
        private CheckBox _requirePairing;
        private ListView _peersList;
        private ListView _pairedList;
        private readonly List<TransferRecord> _transfers = new List<TransferRecord>();
        private ListView _appsList;
        private ListView _hotkeysList;
        private TextBox _logBox;
        private TextBox _textTransfer;
        private ProgressBar _progress;
        private NumericUpDown _portInput;
        private TextBox _receiveInput;

        private CheckBox _bleEnabled;
        private CheckBox _minimizeTray;
        private CheckBox _showLinkPage;
        private CheckBox _acrylicBlur;
        private CheckBox _runAtStartup;
        private NotifyIcon _tray;
        private Button _serviceButton;
        private string _lastClipboard = string.Empty;
        private int _currentPage;
        private string _peerSignature = string.Empty;
        private string _pairedSignature = string.Empty;
        private bool _reallyExit;
        private bool _refreshing;
        private readonly Dictionary<int, HotkeyBinding> _registeredHotkeys = new Dictionary<int, HotkeyBinding>();
        private readonly Dictionary<int, DateTime> _hotkeyCooldown = new Dictionary<int, DateTime>();
        private readonly HashSet<string> _executingHotkeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _runningActionChain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _executingLock = new object();
        private readonly object _chainLock = new object();
        private readonly Dictionary<string, List<DateTime>> _chainHits = new Dictionary<string, List<DateTime>>(StringComparer.OrdinalIgnoreCase);

        private bool TryEnterExecuting(string id)
        {
            lock (_executingLock) return _executingHotkeys.Add(id);
        }

        private void ExitExecuting(string id)
        {
            lock (_executingLock) _executingHotkeys.Remove(id);
        }

        private bool TryEnterChain(string id)
        {
            lock (_chainLock)
            {
                if (!_runningActionChain.Add(id)) return false;
                var now = DateTime.UtcNow;
                List<DateTime> hits;
                if (!_chainHits.TryGetValue(id, out hits))
                {
                    hits = new List<DateTime>();
                    _chainHits[id] = hits;
                }
                hits.RemoveAll(t => (now - t).TotalSeconds > 3);
                hits.Add(now);
                if (hits.Count > 8)
                {
                    _runningActionChain.Remove(id);
                    Log.Warn("已强制拦截疑似死循环快捷键: " + id);
                    return false;
                }
                return true;
            }
        }

        private void ExitChain(string id)
        {
            lock (_chainLock) _runningActionChain.Remove(id);
        }

        public MainForm(AppController controller, bool startMinimized = false)
        {
            _controller = controller;
            _startMinimized = startMinimized;
            Text = "KeyDeck · 快捷键中枢";
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            // Fixed-size window: WinForms child painting is not reliable during
            // interactive resize/maximize, so the window cannot be enlarged.
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimumSize = new Size(920, 640);
            Size = new Size(1120, 820);
            BackColor = Theme.BackdropTop;
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }


            BuildUi();
            MakeLabelsTransparent(this);
            BuildTray();

            _controller.LogReceived += OnLogReceived;
            _controller.PeersChanged += OnPeersChanged;
            _controller.TransferChanged += OnTransferChanged;
            _controller.FileReceived += OnFileReceived;
            _controller.ClipboardFromPhone += OnClipboardFromPhone;
            _controller.PhoneTextReceived += OnPhoneTextReceived;
            _controller.HotkeyRequested += OnRemoteHotkeyRequested;
            _controller.ActionCommandRequested += OnRemoteActionCommand;

            _refresh = new Timer { Interval = 1000 };
            _refresh.Tick += (s, e) => RefreshState();
            _refresh.Start();

            // Rotate the one-time pairing code periodically so an old QR / code
            // stops working even if this instance keeps running for days.
            _pairRotateTimer = new Timer { Interval = 180000 };
            _pairRotateTimer.Tick += (s, e) =>
            {
                try
                {
                    if (!_controller.Settings.ShowLinkPage || !_controller.Settings.RequirePairing) return;
                    _controller.RotatePairCode();
                    RefreshState();
                }
                catch { }
            };
            _pairRotateTimer.Start();

            _resizeRepaintTimer = new Timer { Interval = 120 };
            _resizeRepaintTimer.Tick += (s, e) =>
            {
                _resizeRepaintTimer.Stop();
                if (_currentPage >= 0 && _currentPage < _pages.Count)
                {
                    _pages[_currentPage].PerformLayout();
                    _pages[_currentPage].Invalidate(true);
                }
            };
            Resize += (s, e) =>
            {
                if (_resizeRepaintTimer == null) return;
                _resizeRepaintTimer.Stop();
                _resizeRepaintTimer.Start();
            };

            Shown += OnShown;
            Resize += OnFormResize;
            FormClosing += OnFormClosing;
            FormClosed += OnFormClosed;
            RefreshState();
        }

        private void BuildUi()
        {
            var header = new Panel { Dock = DockStyle.Top, Height = 82, BackColor = Theme.Chrome };
            _chromePanels.Add(header);
            header.Paint += (s, e) => { using (var pen = new Pen(Line)) e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1); };
            Controls.Add(header);

            var logo = new PictureBox
            {
                Left = 24,
                Top = 17,
                Width = 48,
                Height = 48,
                SizeMode = PictureBoxSizeMode.Zoom,
                Image = Icon == null ? null : Icon.ToBitmap()
            };
            header.Controls.Add(logo);

            var title = new Label
            {
                Text = "KeyDeck",
                Font = new Font("Microsoft YaHei UI", 18F, FontStyle.Bold),
                ForeColor = TextColor,
                AutoSize = true,
                Left = 84,
                Top = 10
            };
            header.Controls.Add(title);

            var subtitle = new Label
            {
                Text = "电脑快捷键中枢 · 手机远程控制 · 互联可选",
                ForeColor = Muted,
                AutoSize = true,
                Left = 86,
                Top = title.Top + title.PreferredHeight + 2
            };
            header.Controls.Add(subtitle);
            header.Height = Math.Max(82, subtitle.Top + subtitle.PreferredHeight + 10);

            var headerStatus = new Panel { Dock = DockStyle.Right, Width = 300, BackColor = Theme.Chrome };
            _chromePanels.Add(headerStatus);
            header.Controls.Add(headerStatus);
            _statusDot = new Label
            {
                Text = "●",
                ForeColor = Muted,
                Font = new Font("Microsoft YaHei UI", 13F),
                AutoSize = true,
                Left = 30,
                Top = 24
            };
            headerStatus.Controls.Add(_statusDot);
            _statusText = new Label
            {
                Text = "服务未启动",
                ForeColor = TextColor,
                AutoSize = true,
                Left = 0,
                Top = 22
            };
            headerStatus.Controls.Add(_statusText);
            _headerPeerCount = new Label
            {
                Text = "暂无手机连接",
                ForeColor = Muted,
                AutoSize = true,
                Left = 0,
                Top = 46
            };
            headerStatus.Controls.Add(_headerPeerCount);
            Action placeStatusText = () =>
            {
                _statusText.Left = _statusDot.Right + 6;
                _headerPeerCount.Left = _statusText.Left;
            };
            headerStatus.Layout += (s, e) => placeStatusText();
            placeStatusText();

            var sidebar = new Panel { Dock = DockStyle.Left, Width = 184, BackColor = Theme.Chrome, Padding = new Padding(14, 16, 14, 16) };
            _chromePanels.Add(sidebar);
            Controls.Add(sidebar);
            sidebar.Paint += (s, e) => { using (var pen = new Pen(Line)) e.Graphics.DrawLine(pen, sidebar.Width - 1, 0, sidebar.Width - 1, sidebar.Height); };

            _navFontNormal = new Font("Microsoft YaHei UI", 10F);
            _navFontBold = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
            string[] names = { "快捷操作", "互联", "设置", "关于" };
            for (int i = 0; i < names.Length; i++)
            {
                int index = i;
                var button = new Button
                {
                    Text = names[i],
                    TextAlign = ContentAlignment.MiddleLeft,
                    FlatStyle = FlatStyle.Flat,
                    FlatAppearance = { BorderSize = 0 },
                    Height = 44,
                    Width = 152,
                    Top = 6 + i * 50,
                    Left = 4,
                    BackColor = Theme.Chrome,
                    ForeColor = TextColor,
                    Font = _navFontNormal,
                    Padding = new Padding(14, 0, 0, 0),
                    Cursor = Cursors.Hand
                };
                button.Click += (s, e) => SelectPage(index);
                sidebar.Controls.Add(button);
                _navButtons.Add(button);
            }

            var version = new Label
            {
                Text = "v" + Protocol.Version,
                ForeColor = Muted,
                AutoSize = true,
                Left = 20,
                Top = 420
            };
            sidebar.Controls.Add(version);
            sidebar.Resize += (s, e) => version.Top = Math.Max(6, sidebar.Height - 34);

            var content = new Panel { Dock = DockStyle.Fill, BackColor = Bg, Padding = new Padding(22, 18, 22, 16) };
            Controls.Add(content);
            content.BringToFront();

            _pages.Add(BuildQuickPage());
            _pages.Add(BuildLinkPage());
            _pages.Add(BuildSettingsPage());
            _pages.Add(BuildAboutPage());
            foreach (var page in _pages)
            {
                page.Dock = DockStyle.Fill;
                page.Visible = false;
                content.Controls.Add(page);
            }

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 30, BackColor = Theme.Chrome };
            _chromePanels.Add(bottom);
            bottom.Paint += (s, e) => { using (var pen = new Pen(Line)) e.Graphics.DrawLine(pen, 0, 0, bottom.Width, 0); };
            Controls.Add(bottom);
            _bottomLeft = new Label { Text = "本机地址: -", ForeColor = Muted, AutoSize = true, Left = 22, Top = 7 };
            bottom.Controls.Add(_bottomLeft);
            _bottomRight = new Label { Text = "", ForeColor = Muted, AutoSize = true, Top = 7, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            bottom.Controls.Add(_bottomRight);
            bottom.Resize += (s, e) => PositionBottomRight();
            PositionBottomRight();

            ApplyLinkVisibility();
            SelectPage(0);
        }

        private Panel BuildLinkPage()
        {
            var page = NewScrollPage();
            BuildDeviceCards(page);
            BuildFileCards(page);
            return page;
        }

        private void BuildDeviceCards(Panel page)
        {
            var top = NewCard(340);
            var topTitle = NewTitle("连接设置管理");
            top.Controls.Add(topTitle);

            var connectHint = NewMuted("手机和电脑连接同一个 Wi-Fi。手机 App 会自动发现本机，也可以手动输入下面的 IP。", 18, 0, 700);
            connectHint.AutoSize = true;
            connectHint.MaximumSize = new Size(700, 0);
            connectHint.Top = topTitle.Bottom + 8;
            top.Controls.Add(connectHint);
            top.PerformLayout();
            top.Resize += (s, e) => connectHint.MaximumSize = new Size(Math.Max(200, top.Width - 36), 0);

            _pairCodeLabel = new Label
            {
                Text = "000 000",
                Font = new Font("Consolas", 28F, FontStyle.Bold),
                ForeColor = Accent,
                AutoSize = true,
                Left = 18,
                Top = connectHint.Bottom + 12
            };
            top.Controls.Add(_pairCodeLabel);

            var pairHint = new Label
            {
                Text = "首次配对码（在手机上输入一次，之后自动记住）",
                ForeColor = Muted,
                AutoSize = true,
                Left = 22,
                Top = _pairCodeLabel.Bottom + 2
            };
            top.Controls.Add(pairHint);

            _pairQr = new PictureBox
            {
                Width = 154,
                Height = 154,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Left = top.Width - 176,
                Top = connectHint.Bottom + 8,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Visible = false
            };
            top.Controls.Add(_pairQr);

            _pairMode = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 154,
                Left = top.Width - 186,
                Top = _pairQr.Top + _pairQr.Height + 8,
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            _pairMode.Items.Add("手机 App");
            _pairMode.Items.Add("网页浏览器");
            _pairMode.SelectedIndex = string.Equals(_controller.Settings.DefaultConnectMode, "web", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _pairMode.SelectedIndexChanged += (s, e) =>
            {
                _controller.Settings.DefaultConnectMode = _pairMode.SelectedIndex == 1 ? "web" : "app";
                _controller.SaveSettings();
                UpdatePairQr(LinkServer.LocalIPv4Addresses());
            };
            top.Controls.Add(_pairMode);

            _serviceStatus = new Label
            {
                Text = "服务未启动",
                ForeColor = Muted,
                AutoSize = false,
                Width = 230,
                Height = 24,
                Left = 560,
                Top = 22,
                TextAlign = ContentAlignment.MiddleRight,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold)
            };
            top.Controls.Add(_serviceStatus);
            top.Resize += (s, e) => _serviceStatus.Left = top.Width - _serviceStatus.Width - 12;

            _requirePairing = new CheckBox
            {
                Text = "连接时需要配对码",
                Checked = true,
                AutoSize = true,
                Left = 22,
                Top = pairHint.Bottom + 10,
                ForeColor = TextColor
            };
            _requirePairing.CheckedChanged += (s, e) =>
            {
                if (_refreshing) return;
                _controller.Settings.RequirePairing = _requirePairing.Checked;
                _controller.SaveSettings();
            };
            top.Controls.Add(_requirePairing);

            _ipLabel = new Label
            {
                Text = "本机地址: 正在获取...",
                ForeColor = TextColor,
                AutoSize = true,
                Left = 22,
                Top = _requirePairing.Bottom + 8
            };
            top.Controls.Add(_ipLabel);

            _installLabel = new Label
            {
                Text = "手机首次安装：把 APK 放到程序目录，手机浏览器打开下载页",
                ForeColor = Muted,
                AutoSize = false,
                Width = 480,
                Height = 42,
                Left = 22,
                Top = _ipLabel.Bottom + 6
            };
            top.Controls.Add(_installLabel);

            int left = 22;
            int buttonsTop = _installLabel.Bottom + 14;
            var copy = SmallButton("复制配对码", 112);
            copy.Left = left; copy.Top = buttonsTop;
            copy.Click += async (s, e) =>
            {
                if (_controller.Clipboard == null) { SetTransientStatus("剪贴板服务未启动"); return; }
                try
                {
                    await _controller.Clipboard.SetTextAsync(_controller.Settings.PairCode);
                    SetTransientStatus("配对码已复制");
                }
                catch (Exception ex) { SetTransientStatus("复制失败：" + ex.Message); }
            };
            top.Controls.Add(copy);

            var reset = SmallButton("重置配对", 100);
            reset.Left = left += 122; reset.Top = buttonsTop;
            reset.Click += (s, e) =>
            {
                if (MessageBox.Show(this, "确定清空所有已配对手机并生成新配对码？", "重置配对", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                _controller.ResetPairing();
                RefreshState();
                SetTransientStatus("配对信息已重置");
            };
            top.Controls.Add(reset);

            var firewall = SmallButton("防火墙放行", 110);
            firewall.Left = left += 110; firewall.Top = buttonsTop;
            firewall.Click += (s, e) => AddFirewallRule();
            top.Controls.Add(firewall);

            _serviceButton = SmallButton("停止服务", 100);
            _serviceButton.Left = left += 120; _serviceButton.Top = buttonsTop;
            _serviceButton.Click += (s, e) => ToggleService();
            top.Controls.Add(_serviceButton);

            top.Height = buttonsTop + 32 + 18;
            AddCard(page, top);

            var peers = NewCard(150);
            var peersTitle = NewTitle("连接信息");
            peers.Controls.Add(peersTitle);
            var peersHint = NewMuted("手机连接状态和已保存的配对设备分开查看，弹窗内数据完整，可滚动浏览。", 18, 0, 760);
            peersHint.AutoSize = true;
            peersHint.MaximumSize = new Size(760, 0);
            peersHint.Top = peersTitle.Bottom + 6;
            peers.Controls.Add(peersHint);
            var connectionInfo = SmallButton("查看连接信息", 140);
            connectionInfo.Left = 18;
            connectionInfo.Top = 84;
            connectionInfo.Click += (s, e) => ShowConnectionInfoDialog();
            peers.Controls.Add(connectionInfo);
            AddCard(page, peers);
        }

        private void ShowConnectionInfoDialog()
        {
            using (var form = new Form
            {
                Text = "连接信息",
                Width = 980,
                Height = 620,
                MinimumSize = new Size(760, 520),
                StartPosition = FormStartPosition.CenterParent,
                BackColor = Bg,
                Font = new Font("Microsoft YaHei UI", 9F),
                AutoScaleMode = AutoScaleMode.Dpi,
                AutoScaleDimensions = new SizeF(96F, 96F)
            })
            {
                var connectedTitle = new Label
                {
                    Text = "当前已连接手机",
                    Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
                    ForeColor = TextColor,
                    AutoSize = true,
                    Left = 18,
                    Top = 16
                };
                form.Controls.Add(connectedTitle);

                var connected = NewListView();
                connected.Columns.Add("设备", 190);
                connected.Columns.Add("通道", 70);
                connected.Columns.Add("地址", 170);
                connected.Columns.Add("连接时间", 170);
                connected.Columns.Add("设备 ID", 220);
                connected.Columns.Add("文件传输", 90);
                connected.SetBounds(18, 46, form.ClientSize.Width - 36, 180);
                connected.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;

                var peers = _controller.Server != null ? _controller.Server.Peers : new List<IPeer>();
                foreach (var peer in peers)
                {
                    var item = new ListViewItem(peer.DeviceName ?? "手机");
                    item.Tag = peer.DeviceId;
                    item.SubItems.Add(peer.Channel ?? "-");
                    item.SubItems.Add(peer.Address ?? "-");
                    item.SubItems.Add(peer.ConnectedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
                    item.SubItems.Add(peer.DeviceId ?? "-");
                    item.SubItems.Add(peer.SupportsFiles ? "支持" : "不支持");
                    connected.Items.Add(item);
                }
                form.Controls.Add(connected);
                if (connected.Items.Count == 0)
                {
                    connected.Visible = false;
                    form.Controls.Add(new Label
                    {
                        Text = "当前没有手机或网页端连接。",
                        ForeColor = Muted,
                        AutoSize = true,
                        Left = 18,
                        Top = 56
                    });
                }

                var pairedTitle = new Label
                {
                    Text = "已保存的配对设备",
                    Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
                    ForeColor = TextColor,
                    AutoSize = true,
                    Left = 18,
                    Top = 242
                };
                form.Controls.Add(pairedTitle);

                var paired = NewListView();
                paired.Columns.Add("设备", 190);
                paired.Columns.Add("在线状态", 90);
                paired.Columns.Add("最后连接", 170);
                paired.Columns.Add("最后地址", 170);
                paired.Columns.Add("设备 ID", 220);
                paired.SetBounds(18, 272, form.ClientSize.Width - 36, form.ClientSize.Height - 386);
                paired.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right | AnchorStyles.Bottom;

                var pairedList = _controller.Pairs.All();
                foreach (var device in pairedList)
                {
                    bool online = peers.Any(p => string.Equals(p.DeviceId, device.DeviceId, StringComparison.OrdinalIgnoreCase));
                    var item = new ListViewItem(string.IsNullOrWhiteSpace(device.Name) ? "手机" : device.Name);
                    item.Tag = device.DeviceId;
                    item.SubItems.Add(online ? "在线" : "离线");
                    item.SubItems.Add(device.LastSeenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
                    item.SubItems.Add(string.IsNullOrWhiteSpace(device.LastAddress) ? "-" : device.LastAddress);
                    item.SubItems.Add(string.IsNullOrWhiteSpace(device.DeviceId) ? "-" : device.DeviceId);
                    paired.Items.Add(item);
                }
                form.Controls.Add(paired);
                if (paired.Items.Count == 0)
                {
                    paired.Visible = false;
                    var pairedEmpty = new Label
                    {
                        Text = "还没有保存的手机配对。\n网页端登录不会显示在这里；手机首次连接需要在“互联”页输入配对码。",
                        ForeColor = Muted,
                        AutoSize = false,
                        Left = 18,
                        Top = 280,
                        Width = form.ClientSize.Width - 36,
                        Height = 44
                    };
                    form.Controls.Add(pairedEmpty);
                }

                var disconnect = new Button
                {
                    Text = "断开选中手机",
                    Width = 132,
                    Height = 32,
                    Left = 18,
                    Top = form.ClientSize.Height - 46,
                    Anchor = AnchorStyles.Left | AnchorStyles.Bottom
                };
                disconnect.Click += (s, e) =>
                {
                    if (connected.SelectedItems.Count == 0)
                    {
                        MessageBox.Show(form, "请先在上方“当前已连接手机”中选择一台。", "连接信息", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    string id = connected.SelectedItems[0].Tag as string;
                    if (string.IsNullOrEmpty(id)) return;
                    bool isWeb = _controller.Server != null &&
                        _controller.Server.Peers.Any(p => p.IsWeb && string.Equals(p.DeviceId, id, StringComparison.OrdinalIgnoreCase));
                    if (_controller.Server != null) _controller.Server.DisconnectPeer(id, true);
                    if (isWeb)
                    {
                        SetTransientStatus("已断开网页端，30 分钟内不会自动重连");
                    }
                    else
                    {
                        _controller.RotatePairCode();
                        SetTransientStatus("已断开手机，配对码已刷新");
                    }
                    form.DialogResult = DialogResult.OK;
                    form.Close();
                };
                form.Controls.Add(disconnect);

                var delete = new Button
                {
                    Text = "删除选中配对",
                    Width = 132,
                    Height = 32,
                    Left = 160,
                    Top = form.ClientSize.Height - 46,
                    Anchor = AnchorStyles.Left | AnchorStyles.Bottom
                };
                delete.Click += (s, e) =>
                {
                    if (paired.SelectedItems.Count == 0)
                    {
                        MessageBox.Show(form, "请先在下方“已保存的配对设备”中选择一台。", "连接信息", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    string id = paired.SelectedItems[0].Tag as string;
                    if (string.IsNullOrEmpty(id)) return;
                    if (_controller.Server != null) _controller.Server.DisconnectPeer(id, true);
                    _controller.Pairs.Remove(id);
                    _controller.RotatePairCode();
                    SetTransientStatus("已删除配对设备，配对码已刷新");
                    form.DialogResult = DialogResult.OK;
                    form.Close();
                };
                form.Controls.Add(delete);

                var hint = new Label
                {
                    Text = "断开/删除会同时刷新配对码与二维码。",
                    ForeColor = Muted,
                    AutoSize = true,
                    Left = 304,
                    Top = form.ClientSize.Height - 38
                };
                hint.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
                form.Controls.Add(hint);

                var remaining = _controller.Server != null ? _controller.Server.WebBlockRemaining : TimeSpan.Zero;
                var webBlockNote = new Label
                {
                    Text = remaining > TimeSpan.Zero
                        ? "网页端重连限制剩余约 " + Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes)) + " 分钟（断开网页端后生效）。"
                        : "当前没有网页端重连限制。",
                    ForeColor = remaining > TimeSpan.Zero ? Color.FromArgb(180, 83, 9) : Muted,
                    AutoSize = true,
                    Left = 18,
                    Top = form.ClientSize.Height - 78,
                    Anchor = AnchorStyles.Left | AnchorStyles.Bottom
                };
                form.Controls.Add(webBlockNote);
                var allowWeb = new Button
                {
                    Text = "允许网页端重新连接",
                    Width = 190,
                    Height = 32,
                    Left = 302,
                    Top = form.ClientSize.Height - 46,
                    Anchor = AnchorStyles.Left | AnchorStyles.Bottom,
                    Enabled = remaining > TimeSpan.Zero
                };
                allowWeb.Click += (s2, e2) =>
                {
                    if (_controller.Server != null) _controller.Server.ClearWebBlock();
                    SetTransientStatus("已允许网页端重新连接");
                    form.DialogResult = DialogResult.OK;
                    form.Close();
                };
                form.Controls.Add(allowWeb);
                hint.Left = 510;

                var close = new Button
                {
                    Text = "关闭",
                    Width = 90,
                    Height = 32,
                    Left = form.ClientSize.Width - 108,
                    Top = form.ClientSize.Height - 44,
                    DialogResult = DialogResult.OK,
                    Anchor = AnchorStyles.Right | AnchorStyles.Bottom
                };
                form.Controls.Add(close);
                form.CancelButton = close;
                form.AcceptButton = close;
                Theme.Apply(form);
                // Bottom-row positions must be computed after DPI autoscaling;
                // otherwise the buttons end up clipped below the client area.
                form.Shown += (s3, e3) =>
                {
                    int h = form.ClientSize.Height;
                    int bottom = h - 46;
                    disconnect.Top = bottom;
                    delete.Top = bottom;
                    allowWeb.Top = bottom;
                    close.Top = h - 44;
                    hint.Top = h - 38;
                    webBlockNote.Top = h - 78;
                    paired.Height = Math.Max(80, h - 386);
                };
                form.ShowDialog(this);
            }
        }

        private void ShowTransferHistoryDialog()
        {
            using (var form = new Form
            {
                Text = "传输记录",
                Width = 1080,
                Height = 600,
                MinimumSize = new Size(820, 460),
                StartPosition = FormStartPosition.CenterParent,
                BackColor = Bg,
                Font = new Font("Microsoft YaHei UI", 9F)
            })
            {
                var list = NewListView();
                list.Columns.Add("时间", 150);
                list.Columns.Add("文件", 220);
                list.Columns.Add("方向", 70);
                list.Columns.Add("大小", 100);
                list.Columns.Add("状态", 80);
                list.Columns.Add("完整路径 / 错误", 430);
                list.SetBounds(18, 18, form.ClientSize.Width - 36, form.ClientSize.Height - 92);
                list.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right | AnchorStyles.Bottom;
                list.ShowItemToolTips = true;

                foreach (var record in _transfers)
                {
                    var item = new ListViewItem(record.Time.ToString("yyyy-MM-dd HH:mm:ss"));
                    item.SubItems.Add(string.IsNullOrWhiteSpace(record.FileName) ? "-" : record.FileName);
                    item.SubItems.Add(record.Direction ?? "-");
                    item.SubItems.Add(Protocol.HumanSize(record.Total));
                    item.SubItems.Add(record.Failed ? "失败" : "完成");
                    string detail = record.Failed && !string.IsNullOrWhiteSpace(record.Error)
                        ? "错误：" + record.Error
                        : (string.IsNullOrWhiteSpace(record.FullPath) ? "-" : record.FullPath);
                    item.SubItems.Add(detail);
                    item.ToolTipText = detail;
                    list.Items.Add(item);
                }
                form.Controls.Add(list);

                var hint = new Label
                {
                    Text = _transfers.Count == 0
                        ? "还没有传输记录。发送或接收文件后会显示在这里。"
                        : "共 " + _transfers.Count + " 条记录；完整路径列可横向滚动查看。",
                    ForeColor = Muted,
                    AutoSize = true,
                    Left = 18,
                    Top = form.ClientSize.Height - 56
                };
                hint.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
                form.Controls.Add(hint);

                var copy = new Button
                {
                    Text = "复制路径",
                    Width = 100,
                    Height = 32,
                    Left = 18,
                    Top = form.ClientSize.Height - 36,
                    Anchor = AnchorStyles.Left | AnchorStyles.Bottom
                };
                copy.Click += (s, e) =>
                {
                    if (list.SelectedItems.Count == 0) return;
                    var detail = list.SelectedItems[0].SubItems[5].Text;
                    try { Clipboard.SetText(detail); } catch { }
                };
                form.Controls.Add(copy);

                var remaining = _controller.Server != null ? _controller.Server.WebBlockRemaining : TimeSpan.Zero;
                var webBlockNote = new Label
                {
                    Text = remaining > TimeSpan.Zero
                        ? "网页端重连限制剩余约 " + Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes)) + " 分钟（断开网页端后生效）。"
                        : "当前没有网页端重连限制。",
                    ForeColor = remaining > TimeSpan.Zero ? Color.FromArgb(180, 83, 9) : Muted,
                    AutoSize = true,
                    Left = 18,
                    Top = form.ClientSize.Height - 78
                };
                form.Controls.Add(webBlockNote);
                var allowWeb = new Button
                {
                    Text = "允许网页端重新连接",
                    Width = 190,
                    Height = 32,
                    Left = 302,
                    Top = form.ClientSize.Height - 46,
                    Enabled = remaining > TimeSpan.Zero
                };
                allowWeb.Click += (s2, e2) =>
                {
                    if (_controller.Server != null) _controller.Server.ClearWebBlock();
                    SetTransientStatus("已允许网页端重新连接");
                    form.DialogResult = DialogResult.OK;
                    form.Close();
                };
                form.Controls.Add(allowWeb);
                hint.Left = 510;

                var close = new Button
                {
                    Text = "关闭",
                    Width = 90,
                    Height = 32,
                    Left = form.ClientSize.Width - 108,
                    Top = form.ClientSize.Height - 36,
                    DialogResult = DialogResult.OK,
                    Anchor = AnchorStyles.Right | AnchorStyles.Bottom
                };
                form.Controls.Add(close);
                form.CancelButton = close;
                form.AcceptButton = close;
                Theme.Apply(form);
                form.ShowDialog(this);
            }
        }

        private Panel BuildQuickPage()
        {
            var page = NewScrollPage();

            var intro = NewCard(108);
            var introTitle = NewTitle("电脑快捷键控制");
            intro.Controls.Add(introTitle);
            var introHint = NewMuted("电脑快捷键是主入口；手机 App 是可选的远程控制，可打开网址、按标签启动电脑应用、触发按键组合或系统/窗口命令。", 18, 0, 760);
            introHint.AutoSize = true;
            introHint.MaximumSize = new Size(760, 0);
            introHint.Top = introTitle.Bottom + 8;
            intro.Controls.Add(introHint);
            intro.PerformLayout();
            intro.Height = introHint.Bottom + 16;
            AddCard(page, intro);

            var apps = NewCard(330);
            var appsTitle = NewTitle("电脑应用标签");
            apps.Controls.Add(appsTitle);
            var appsHint = NewMuted("把 exe、快捷方式拖到列表，或点“添加应用”。手机端会看到这些标签，并可用一键按钮打开。", 18, 0, 760);
            appsHint.AutoSize = true;
            appsHint.MaximumSize = new Size(760, 0);
            appsHint.Top = appsTitle.Bottom + 5;
            apps.Controls.Add(appsHint);

            _appsList = NewListView();
            if (_appsList is WheelListView) ((WheelListView)_appsList).ScrollPage = page;
            _appsList.Columns.Add("标签", 180);
            _appsList.Columns.Add("目标", 520);
            _appsList.Left = 18;
            _appsList.Top = appsHint.Bottom + 6;
            _appsList.Width = apps.Width - 36;
            _appsList.Height = apps.Height - _appsList.Top - 60;
            _appsList.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right | AnchorStyles.Bottom;
            _appsList.AllowDrop = true;
            _appsList.DragEnter += (s, e) =>
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            };
            _appsList.DragDrop += (s, e) =>
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null) return;
                AddAppFiles(files);
            };
            _appsList.DoubleClick += (s, e) => RenameSelectedApp();
            apps.Controls.Add(_appsList);

            var addApp = SmallButton("添加应用", 100);
            addApp.Left = 18; addApp.Top = 282; addApp.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            addApp.Click += (s, e) => ChooseApps();
            apps.Controls.Add(addApp);

            var renameApp = SmallButton("重命名", 90);
            renameApp.Left = 128; renameApp.Top = 282; renameApp.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            renameApp.Click += (s, e) => RenameSelectedApp();
            apps.Controls.Add(renameApp);

            var removeApp = SmallButton("移除", 80);
            removeApp.Left = 228; removeApp.Top = 282; removeApp.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            removeApp.Click += (s, e) => RemoveSelectedApp();
            apps.Controls.Add(removeApp);
            AddCard(page, apps);

            var hotkeys = NewCard(390);
            var hotkeyTitle = NewTitle("电脑快捷键与动作");
            hotkeys.Controls.Add(hotkeyTitle);
            var hotkeyHint = NewMuted("全局快捷键在电脑任意窗口生效；点左侧胶囊开关启用/禁用，也可以添加“切换快捷键”动作，由其他快捷键控制它。", 18, 0, 760);
            hotkeyHint.AutoSize = true;
            hotkeyHint.MaximumSize = new Size(760, 0);
            hotkeyHint.Top = hotkeyTitle.Bottom + 5;
            hotkeys.Controls.Add(hotkeyHint);

            _hotkeysList = NewListView();
            if (_hotkeysList is WheelListView) ((WheelListView)_hotkeysList).ScrollPage = page;
            _hotkeysList.Columns.Add("启用", 72);
            _hotkeysList.Columns.Add("名称", 160);
            _hotkeysList.Columns.Add("快捷键", 120);
            _hotkeysList.Columns.Add("动作", 70);
            _hotkeysList.Columns.Add("状态", 80);
            _hotkeysList.Left = 18;
            _hotkeysList.Top = hotkeyHint.Bottom + 12;
            _hotkeysList.Width = hotkeys.Width - 36;
            _hotkeysList.Height = hotkeys.Height - _hotkeysList.Top - 60;
            _hotkeysList.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right | AnchorStyles.Bottom;
            _hotkeysList.DoubleClick += (s, e) => EditSelectedHotkey();
            if (_hotkeysList is WheelListView)
                ((WheelListView)_hotkeysList).LeftButtonDownFilter = point =>
                {
                    var hit = _hotkeysList.HitTest(point);
                    if (hit.Item == null || ColumnAt(_hotkeysList, point.X) != 0) return false;
                    var binding = hit.Item.Tag as HotkeyBinding;
                    if (binding != null) ToggleHotkeyBinding(binding);
                    return true;
                };
            hotkeys.Controls.Add(_hotkeysList);

            var addHk = SmallButton("添加快捷键", 110);
            addHk.Left = 18; addHk.Top = 332; addHk.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            addHk.Click += (s, e) => AddHotkey();
            hotkeys.Controls.Add(addHk);

            var editHk = SmallButton("编辑", 70);
            editHk.Left = 138; editHk.Top = 332; editHk.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            editHk.Click += (s, e) => EditSelectedHotkey();
            hotkeys.Controls.Add(editHk);

            var removeHk = SmallButton("删除", 70);
            removeHk.Left = 218; removeHk.Top = 332; removeHk.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            removeHk.Click += (s, e) => RemoveSelectedHotkey();
            hotkeys.Controls.Add(removeHk);

            var testHk = SmallButton("测试动作", 105);
            testHk.Left = 298; testHk.Top = 332; testHk.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            testHk.Click += (s, e) => TestSelectedHotkey();
            hotkeys.Controls.Add(testHk);
            AddCard(page, hotkeys);

            RefreshApps();
            RefreshHotkeys();
            return page;
        }

        private void ChooseApps()
        {
            using (var dialog = new OpenFileDialog
            {
                Title = "选择要添加到手机快捷操作的应用",
                Multiselect = true,
                Filter = "程序或快捷方式|*.exe;*.lnk;*.bat;*.cmd|所有文件|*.*"
            })
            {
                if (dialog.ShowDialog(this) == DialogResult.OK) AddAppFiles(dialog.FileNames);
            }
        }

        private void AddAppFiles(IEnumerable<string> files)
        {
            int added = 0;
            foreach (string file in files)
            {
                if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) continue;
                string full;
                try { full = Path.GetFullPath(file); } catch { continue; }
                if (_controller.Settings.Apps.Any(a => string.Equals(a.Target, full, StringComparison.OrdinalIgnoreCase))) continue;
                string label = Path.GetFileNameWithoutExtension(full);
                if (string.IsNullOrWhiteSpace(label)) label = "应用";
                string unique = label;
                int n = 2;
                while (_controller.Settings.Apps.Any(a => string.Equals(a.Label, unique, StringComparison.OrdinalIgnoreCase)))
                    unique = label + " " + (n++);
                _controller.Settings.Apps.Add(new AppEntry { Label = unique, Target = full });
                added++;
            }
            if (added > 0)
            {
                RefreshApps();
                _controller.NotifyAppsChanged();
                SetTransientStatus("已添加 " + added + " 个应用标签");
            }
        }

        private void RenameSelectedApp()
        {
            if (_appsList == null || _appsList.SelectedItems.Count == 0) return;
            var app = _appsList.SelectedItems[0].Tag as AppEntry;
            if (app == null) return;
            string label = Prompt.Show(this, "重命名应用标签", "手机端显示的标签", app.Label);
            if (string.IsNullOrWhiteSpace(label)) return;
            if (_controller.Settings.Apps.Any(a => a != app && string.Equals(a.Label, label.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(this, "标签已存在，请换一个。", "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            app.Label = label.Trim();
            RefreshApps();
            _controller.NotifyAppsChanged();
        }

        private void RemoveSelectedApp()
        {
            if (_appsList == null || _appsList.SelectedItems.Count == 0) return;
            var app = _appsList.SelectedItems[0].Tag as AppEntry;
            if (app == null) return;
            if (MessageBox.Show(this, "移除应用标签 “" + app.Label + "”？", "KeyDeck",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _controller.Settings.Apps.Remove(app);
            RefreshApps();
            _controller.NotifyAppsChanged();
        }

        private void RefreshApps()
        {
            if (_appsList == null) return;
            _appsList.BeginUpdate();
            try
            {
                _appsList.Items.Clear();
                foreach (var app in _controller.Settings.Apps)
                {
                    var item = new ListViewItem(app.Label);
                    item.SubItems.Add(app.Target);
                    item.Tag = app;
                    _appsList.Items.Add(item);
                }
            }
            finally { _appsList.EndUpdate(); }
        }

        private void AddHotkey()
        {
            using (var dialog = new HotkeyDialog(null, NextDefaultHotkeyName(), _controller.Settings.Hotkeys))
            {
                dialog.Validator = result =>
                {
                    if (HotkeyLabelExists(result.Label, null))
                        return "名称 “" + result.Label + "” 已存在，请换一个。";
                    if (HotkeyComboExists(result.Combo, null) &&
                        MessageBox.Show(this, "该组合键与已有快捷键重复，仍要创建吗？\n重复可能导致其中一个无法注册。",
                            "快捷键重复", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                        return "组合键重复，未保存";
                    return null;
                };
                if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Result == null) return;
                _controller.Settings.Hotkeys.Add(dialog.Result);
                PersistHotkeys();
                RefreshHotkeys();
                if (dialog.Result.Enabled && !_registeredHotkeys.Values.Contains(dialog.Result))
                {
                    MessageBox.Show(this, "该快捷键未能注册，可能已被系统或其他程序占用。\n可以换一个组合键。",
                        "快捷键未注册", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private string NextDefaultHotkeyName()
        {
            for (int i = 1; i < 100000; i++)
            {
                string name = "快捷键" + i;
                if (!HotkeyLabelExists(name, null)) return name;
            }
            return "快捷键";
        }

        private bool HotkeyLabelExists(string label, HotkeyBinding except)
        {
            if (string.IsNullOrWhiteSpace(label)) return false;
            return _controller.Settings.Hotkeys.Any(h => h != except &&
                string.Equals(h.Label, label.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private bool HotkeyComboExists(string combo, HotkeyBinding except)
        {
            uint mods, key;
            string error;
            if (!HotkeyParser.TryParse(combo, out mods, out key, out error)) return false;
            string normalized = HotkeyParser.Format(mods, key);
            return _controller.Settings.Hotkeys.Any(h => h != except &&
                string.Equals(h.Combo, normalized, StringComparison.OrdinalIgnoreCase));
        }

        private void EditSelectedHotkey()
        {
            if (_hotkeysList == null || _hotkeysList.SelectedItems.Count == 0) return;
            var binding = _hotkeysList.SelectedItems[0].Tag as HotkeyBinding;
            if (binding == null) return;
            using (var dialog = new HotkeyDialog(binding, null, _controller.Settings.Hotkeys))
            {
                dialog.Validator = result =>
                {
                    if (HotkeyLabelExists(result.Label, binding))
                        return "名称 “" + result.Label + "” 已存在，请换一个。";
                    if (HotkeyComboExists(result.Combo, binding) &&
                        MessageBox.Show(this, "该组合键与其他快捷键重复，仍要保存吗？\n重复可能导致其中一个无法注册。",
                            "快捷键重复", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                        return "组合键重复，未保存";
                    return null;
                };
                if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Result == null) return;
                int index = _controller.Settings.Hotkeys.IndexOf(binding);
                if (index >= 0) _controller.Settings.Hotkeys[index] = dialog.Result;
                PersistHotkeys();
                RefreshHotkeys();
                if (dialog.Result.Enabled && !_registeredHotkeys.Values.Contains(dialog.Result))
                {
                    MessageBox.Show(this, "该快捷键未能注册，可能已被系统或其他程序占用。\n可以换一个组合键。",
                        "快捷键未注册", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void RemoveSelectedHotkey()
        {
            if (_hotkeysList == null || _hotkeysList.SelectedItems.Count == 0) return;
            var binding = _hotkeysList.SelectedItems[0].Tag as HotkeyBinding;
            if (binding == null) return;
            if (binding.Protected)
            {
                MessageBox.Show(this, "“防循环卡死”是保护快捷键，不能删除。", "KeyDeck",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (MessageBox.Show(this, "删除快捷键 “" + binding.Label + "”？", "KeyDeck",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _controller.Settings.Hotkeys.Remove(binding);
            PersistHotkeys();
            RefreshHotkeys();
        }

        private void PersistHotkeys()
        {
            _controller.SaveSettings();
            ApplyHotkeys();
        }

        private void ToggleHotkeyBinding(HotkeyBinding binding)
        {
            if (binding == null) return;
            if (binding.Protected)
            {
                SetTransientStatus("“防循环卡死”固定启用，不能关闭");
                return;
            }
            binding.Enabled = !binding.Enabled;
            PersistHotkeys();
            SetTransientStatus(binding.Label + (binding.Enabled ? " 已启用" : " 已禁用"));
        }

        private void RefreshHotkeys()
        {
            if (_hotkeysList == null) return;
            _hotkeysList.BeginUpdate();
            try
            {
                _hotkeysList.Items.Clear();
                foreach (var binding in _controller.Settings.Hotkeys)
                {
                    var item = new ListViewItem(binding.Enabled ? "开" : "关");
                    item.SubItems.Add(binding.Label);
                    item.SubItems.Add(binding.Combo);
                    item.SubItems.Add((binding.Actions == null ? 0 : binding.Actions.Count) + " 个");
                    string status = !binding.Enabled ? "已停用" :
                        _registeredHotkeys.Values.Contains(binding) ? "已注册" : "注册失败";
                    item.SubItems.Add(status);
                    item.Tag = binding;
                    _hotkeysList.Items.Add(item);
                }
            }
            finally { _hotkeysList.EndUpdate(); }
        }

        private void ApplyHotkeys()
        {
            if (Handle == IntPtr.Zero) return;
            foreach (int id in _registeredHotkeys.Keys.ToList())
            {
                try { UnregisterHotKey(Handle, id); } catch { }
            }
            _registeredHotkeys.Clear();
            int nextId = 0x4D00;
            foreach (var binding in _controller.Settings.Hotkeys)
            {
                if (binding == null || !binding.Enabled) continue;
                uint mods, key;
                string error;
                if (!HotkeyParser.TryParse(binding.Combo, out mods, out key, out error))
                {
                    Log.Warn("快捷键 “" + binding.Label + "” 无效: " + error);
                    continue;
                }
                if (!RegisterHotKey(Handle, nextId, mods | HotkeyParser.ModNoRepeat, key))
                {
                    Log.Warn("快捷键注册失败（可能被其他程序占用）: " + binding.Combo);
                    continue;
                }
                _registeredHotkeys[nextId] = binding;
                Log.Info("已注册快捷键: " + binding.Label + " = " + binding.Combo);
                nextId++;
            }
            if (_hotkeysList != null) RefreshHotkeys();
        }

        private async void TestSelectedHotkey()
        {
            if (_hotkeysList == null || _hotkeysList.SelectedItems.Count == 0)
            {
                MessageBox.Show(this, "请先选择一个快捷键。", "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var binding = _hotkeysList.SelectedItems[0].Tag as HotkeyBinding;
            if (binding == null) return;
            if (_controller.Clipboard == null)
            {
                MessageBox.Show(this, "剪贴板/按键服务尚未启动。", "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                await RunBindingActionsAsync(binding);
                SetTransientStatus("已测试执行：" + binding.Label);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "动作执行失败：\n" + ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void ExecuteRegisteredHotkey(int id)
        {
            HotkeyBinding binding;
            if (!_registeredHotkeys.TryGetValue(id, out binding))
            {
                Log.Warn("WM_HOTKEY 未找到绑定: " + id);
                return;
            }
            DateTime last;
            if (_hotkeyCooldown.TryGetValue(id, out last) &&
                (DateTime.UtcNow - last).TotalMilliseconds < 650)
            {
                Log.Warn("已拦截快捷键自触发/循环: " + binding.Label);
                return;
            }
            _hotkeyCooldown[id] = DateTime.UtcNow;
            if (!TryEnterExecuting(binding.Id))
            {
                Log.Warn("已拦截快捷键重入: " + binding.Label);
                return;
            }
            Log.Info("开始执行快捷键: " + binding.Label);
            Task.Run(async () =>
            {
                try
                {
                    await RunBindingActionsAsync(binding);
                    Log.Info("执行快捷键: " + binding.Label);
                }
                catch (Exception ex)
                {
                    Log.Warn("执行快捷键 “" + binding.Label + "” 失败: " + ex.Message);
                }
                finally
                {
                    if (IsHandleCreated)
                    {
                        try { BeginInvoke(new Action(() => ExitExecuting(binding.Id))); } catch { }
                    }
                    else ExitExecuting(binding.Id);
                }
            });
        }

        private bool OnRemoteActionCommand(string type, string arg)
        {
            if (string.IsNullOrWhiteSpace(type)) return false;
            Action execute = () =>
            {
                switch ((type ?? "").ToLowerInvariant())
                {
                    case "enable_hotkey":
                        SetHotkeysEnabled(arg, true);
                        break;
                    case "disable_hotkey":
                        SetHotkeysEnabled(arg, false);
                        break;
                    case "toggle_hotkey":
                        ToggleHotkey(arg);
                        break;
                    case "notify":
                        string text = string.IsNullOrWhiteSpace(arg) ? "KeyDeck 通知" : arg;
                        SetTransientStatus(text);
                        if (_tray != null) _tray.ShowBalloonTip(1800, "KeyDeck", text, ToolTipIcon.Info);
                        break;
                }
            };
            if (InvokeRequired)
            {
                try { BeginInvoke(execute); } catch { return false; }
            }
            else execute();
            return true;
        }

        private bool OnRemoteHotkeyRequested(string hotkeyId)
        {            var binding = _controller.Settings.Hotkeys.FirstOrDefault(h =>
                string.Equals(h.Id, hotkeyId, StringComparison.OrdinalIgnoreCase));
            if (binding == null || !binding.Enabled) return false;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(async () => await ExecuteRemoteBindingAsync(binding)));
                return true;
            }
            _ = ExecuteRemoteBindingAsync(binding);
            return true;
        }

        private async Task ExecuteRemoteBindingAsync(HotkeyBinding binding)
        {
            if (binding == null) return;
            if (!TryEnterExecuting(binding.Id))
            {
                Log.Warn("已拦截远程快捷键重入: " + binding.Label);
                return;
            }
            try
            {
                await RunBindingActionsAsync(binding);
                SetTransientStatus("远程触发：" + binding.Label);
            }
            catch (Exception ex)
            {
                Log.Warn("远程快捷键失败: " + ex.Message);
            }
            finally
            {
                ExitExecuting(binding.Id);
            }
        }

        private async Task RunBindingActionsAsync(HotkeyBinding binding)
        {
            if (binding == null || binding.Actions == null) return;
            if (!TryEnterChain(binding.Id))
            {
                Log.Warn("已拦截动作循环: " + binding.Label);
                return;
            }
            try
            {
                foreach (var action in binding.Actions)
                {
                    if (action == null) continue;
                    if (string.Equals(action.Type, "toggle_hotkey", StringComparison.OrdinalIgnoreCase))
                    {
                        RunOnUi(() => ToggleHotkey(action.Arg));
                        continue;
                    }
                    if (string.Equals(action.Type, "enable_hotkey", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(action.Type, "disable_hotkey", StringComparison.OrdinalIgnoreCase))
                    {
                        bool enable = string.Equals(action.Type, "enable_hotkey", StringComparison.OrdinalIgnoreCase);
                        RunOnUi(() => SetHotkeysEnabled(action.Arg, enable));
                        continue;
                    }
                    if (string.Equals(action.Type, "notify", StringComparison.OrdinalIgnoreCase))
                    {
                        string text = string.IsNullOrWhiteSpace(action.Arg) ? "KeyDeck 快捷键已触发" : action.Arg;
                        RunOnUi(() =>
                        {
                            SetTransientStatus(text);
                            if (_tray != null) _tray.ShowBalloonTip(1800, "KeyDeck", text, ToolTipIcon.Info);
                        });
                        continue;
                    }
                    if (string.Equals(action.Type, "key", StringComparison.OrdinalIgnoreCase))
                    {
                        // If this keystroke is another KeyDeck shortcut, run it inline
                        // instead of injecting a synthetic keystroke.  The chain
                        // guard can then see the whole A→B→A loop and stop it.
                        uint mods, vk;
                        string parseError;
                        if (HotkeyParser.TryParse(action.Arg, out mods, out vk, out parseError))
                        {
                            string combo = HotkeyParser.Format(mods, vk);
                            var target = _controller.Settings.Hotkeys.FirstOrDefault(h => h != null && h.Enabled &&
                                string.Equals(h.Combo, combo, StringComparison.OrdinalIgnoreCase));
                            if (target != null)
                            {
                                if (string.Equals(target.Id, binding.Id, StringComparison.OrdinalIgnoreCase))
                                {
                                    Log.Warn("已拦截快捷键自循环: " + binding.Label);
                                    continue;
                                }
                                await RunBindingActionsAsync(target);
                                continue;
                            }
                        }
                    }
                    await ActionRunner.RunAsync(new[] { action }, _controller.Clipboard, _controller.Settings);
                }
            }
            finally
            {
                ExitChain(binding.Id);
            }
        }

        private void RunOnUi(Action action)
        {
            if (action == null) return;
            if (!InvokeRequired)
            {
                action();
                return;
            }
            if (IsHandleCreated)
            {
                try { Invoke(action); return; } catch { }
            }
            action();
        }

        private void SetHotkeysEnabled(string value, bool enabled)
        {
            bool all = string.IsNullOrWhiteSpace(value) ||
                string.Equals(value, "__all__", StringComparison.OrdinalIgnoreCase);
            int changed = 0;
            foreach (var target in _controller.Settings.Hotkeys)
            {
                if (target == null || target.Protected) continue;
                if (!all && !string.Equals(target.Id, value, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(target.Label, value, StringComparison.OrdinalIgnoreCase)) continue;
                if (target.Enabled != enabled) { target.Enabled = enabled; changed++; }
            }
            PersistHotkeys();
            SetTransientStatus(enabled ? ("已启用 " + (all ? "全部" : "目标") + "快捷键（" + changed + " 个）")
                : ("已停用 " + (all ? "全部" : "目标") + "快捷键（" + changed + " 个）"));
        }

        private void ToggleHotkey(string value)
        {
            var target = HotkeyGraph.ResolveToggleTarget(value, _controller.Settings.Hotkeys);
            if (target == null)
            {
                Log.Warn("切换快捷键失败：找不到目标 " + (value ?? ""));
                return;
            }
            if (target.Protected)
            {
                SetTransientStatus("“防循环卡死”固定启用，不能关闭");
                return;
            }
            target.Enabled = !target.Enabled;
            PersistHotkeys();
            SetTransientStatus(target.Label + (target.Enabled ? " 已启用" : " 已禁用"));
        }

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int dark = 0;
                DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
            }
            catch { }
            Theme.DarkenScrollbars(this);
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);
        private const uint RDW_INVALIDATE = 0x0001;
        private const uint RDW_ERASE = 0x0004;
        private const uint RDW_ALLCHILDREN = 0x0080;
        private const uint RDW_UPDATENOW = 0x0100;

        private const int WM_HOTKEY = 0x0312;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                Log.Info("收到 WM_HOTKEY id=" + m.WParam.ToInt32());
                ExecuteRegisteredHotkey(m.WParam.ToInt32());
                return;
            }

            if (m.Msg == 0x0112) // WM_SYSCOMMAND
            {
                int command = m.WParam.ToInt32() & 0xFFF0;
                if (command == 0xF030) // SC_MAXIMIZE: never allow maximizing
                {
                    m.Result = IntPtr.Zero;
                    return;
                }
            }

            base.WndProc(ref m);
        }

        private void BuildFileCards(Panel page)
        {
            var drop = NewCard(218);
            var dropTitle = NewTitle("WiFi 文件互传");
            drop.Controls.Add(dropTitle);
            var dropHint = NewMuted("把文件拖到下面区域，或点击选择文件。手机会自动保存到“下载/KeyDeck”。", 18, 0, 760);
            dropHint.AutoSize = true;
            dropHint.MaximumSize = new Size(760, 0);
            dropHint.Top = dropTitle.Bottom + 8;
            drop.Controls.Add(dropHint);
            drop.PerformLayout();

            var zone = new Panel
            {
                Left = 18,
                Top = dropHint.Bottom + 12,
                Height = 92,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                AllowDrop = true
            };
            zone.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            drop.Controls.Add(zone);
            drop.Resize += (s, e) => zone.Width = drop.Width - 36;
            var zoneLabel = new Label
            {
                Text = "拖放文件到这里",
                ForeColor = Muted,
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Dock = DockStyle.Fill,
                AllowDrop = true,
                Cursor = Cursors.Hand
            };
            zone.Controls.Add(zoneLabel);
            DragEventHandler zoneDragEnter = (s, e) =>
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            };
            DragEventHandler zoneDragDrop = async (s, e) =>
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null) return;
                try
                {
                    foreach (var file in files) await SendFileAsync(file);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "发送文件失败：\n" + ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            EventHandler zoneClick = async (s, e) =>
            {
                try { await ChooseAndSendFileAsync(); }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "发送文件失败：\n" + ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            zone.DragEnter += zoneDragEnter;
            zone.DragDrop += zoneDragDrop;
            zone.Click += zoneClick;
            // The label covers the whole drop zone, so it must accept drag/drop
            // and clicks itself; WinForms does not bubble these to the parent.
            zoneLabel.DragEnter += zoneDragEnter;
            zoneLabel.DragDrop += zoneDragDrop;
            zoneLabel.Click += zoneClick;

            _progress = new ProgressBar { Left = 18, Top = zone.Bottom + 12, Height = 12, Style = ProgressBarStyle.Continuous };
            _progress.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            drop.Controls.Add(_progress);
            drop.Resize += (s, e) => _progress.Width = drop.Width - 36;
            _transferText = new Label { Text = "等待传输", ForeColor = Muted, AutoSize = true, Left = 18, Top = _progress.Bottom + 8 };
            drop.Controls.Add(_transferText);
            drop.Height = _transferText.Bottom + 16;
            AddCard(page, drop);

            var history = NewCard(78);
            var folder = SmallButton("打开接收文件夹", 140);
            folder.Left = 18;
            folder.Top = 20;
            folder.Click += (s, e) => OpenReceiveFolder();
            history.Controls.Add(folder);

            var choose = SmallButton("选择文件发送", 130);
            choose.Left = 170;
            choose.Top = 20;
            choose.Click += async (s, e) => await ChooseAndSendFileAsync();
            history.Controls.Add(choose);

            var record = SmallButton("查看传输记录", 130);
            record.Left = 312;
            record.Top = 20;
            record.Click += (s, e) => ShowTransferHistoryDialog();
            history.Controls.Add(record);
            AddCard(page, history);

            var textCard = NewCard(230);
            var textTitle = NewTitle("文本传输");
            textCard.Controls.Add(textTitle);

            _textTransfer = new WheelTextBox
            {
                ScrollPage = page,
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                Left = 18,
                Top = textTitle.Bottom + 12,
                Width = textCard.Width - 36,
                Height = 100,
                BackColor = Color.White,
                ForeColor = TextColor,
                BorderStyle = BorderStyle.FixedSingle,
                Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right,
                Text = ""
            };
            textCard.Controls.Add(_textTransfer);
            textCard.Resize += (s, e) => _textTransfer.Width = textCard.Width - 36;

            var sendText = SmallButton("发送文本框内容", 150);
            sendText.Left = 18;
            sendText.Top = 194;
            sendText.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            sendText.Click += (s, e) =>
            {
                string text = _textTransfer.Text;
                if (string.IsNullOrEmpty(text)) { SetTransientStatus("文本框为空"); return; }
                if (_controller.Server == null) { SetTransientStatus("服务未启动，请先启动互联服务"); return; }
                _controller.Server.BroadcastTextToPhone(text);
                if (_controller.WebRemote != null) _controller.WebRemote.SetText(text);
                SetTransientStatus("已发送文本框内容");
            };
            textCard.Controls.Add(sendText);

            var readPhoneText = SmallButton("读取手机文本", 140);
            readPhoneText.Left = 178;
            readPhoneText.Top = 194;
            readPhoneText.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            readPhoneText.Click += (s, e) =>
            {
                try
                {
                    _controller.Server.RequestPhoneText();
                    SetTransientStatus("正在读取手机剪贴板…");
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            textCard.Controls.Add(readPhoneText);

            var clearText = SmallButton("清空文本", 100);
            clearText.Left = 326;
            clearText.Top = 194;
            clearText.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            clearText.Click += (s, e) =>
            {
                _textTransfer.Clear();
                _textTransfer.Focus();
                SetTransientStatus("文本框已清空");
            };
            textCard.Controls.Add(clearText);
            AddCard(page, textCard);
        }

        private Panel BuildLogPage()
        {
            var page = new Panel { BackColor = Bg, Padding = new Padding(0) };
            var card = NewCard(0);
            card.Dock = DockStyle.Fill;
            card.Padding = new Padding(18);
            _logBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                WordWrap = true,
                BackColor = Color.FromArgb(17, 24, 39),
                ForeColor = Color.FromArgb(209, 213, 219),
                Font = new Font("Consolas", 9F),
                BorderStyle = BorderStyle.None,
                Dock = DockStyle.Fill
            };
            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 64, 0, 44) };
            body.Controls.Add(_logBox);
            card.Controls.Add(body);
            var clear = SmallButton("清空日志", 100);
            clear.Left = 0;
            clear.Top = 0;
            clear.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            clear.Click += (s, e) => _logBox.Clear();
            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 40 };
            bottom.Controls.Add(clear);
            card.Controls.Add(bottom);
            card.Controls.Add(NewTitle("运行日志"));
            page.Controls.Add(card);
            return page;
        }

        private Panel BuildSettingsPage()
        {
            var page = NewScrollPage();

            var manage = NewCard(152);
            var manageTitle = NewTitle("连接设置管理");
            manage.Controls.Add(manageTitle);
            var manageHint = NewMuted("已配对手机、断开连接、删除配对和首次配对码，都在“互联”页。", 18, 0, 700);
            manageHint.AutoSize = true;
            manageHint.MaximumSize = new Size(700, 0);
            manageHint.Top = manageTitle.Bottom + 6;
            manage.Controls.Add(manageHint);
            var openManage = ActionButton("打开连接管理", 150);
            openManage.Left = 18;
            openManage.Top = 104;
            openManage.Click += (s, e) => SelectPage(1);
            manage.Controls.Add(openManage);
            AddCard(page, manage);

            var card = NewCard(400);
            card.Controls.Add(NewTitle("连接与同步"));

            card.Controls.Add(new Label { Text = "TCP 端口", Left = 18, Top = 64, AutoSize = true, ForeColor = TextColor });
            _portInput = new NumericUpDown
            {
                Left = 18,
                Top = 86,
                Width = 120,
                Minimum = 1024,
                Maximum = 65500,
                Value = _controller.Settings.Port,
                BackColor = Color.White,
                ForeColor = TextColor,
                BorderStyle = BorderStyle.FixedSingle
            };
            card.Controls.Add(_portInput);
            card.Controls.Add(new Label
            {
                Text = "修改端口后需要重启服务；手机端会自动更新已记住的连接。",
                Left = 150,
                Top = 89,
                AutoSize = true,
                ForeColor = Muted
            });

            card.Controls.Add(new Label { Text = "接收文件夹", Left = 18, Top = 122, AutoSize = true, ForeColor = TextColor });
            _receiveInput = new TextBox
            {
                Left = 18,
                Top = 144,
                Width = 560,
                Text = _controller.Settings.ReceiveFolder,
                BackColor = Color.White,
                ForeColor = TextColor,
                BorderStyle = BorderStyle.FixedSingle
            };
            card.Controls.Add(_receiveInput);
            var browse = SmallButton("浏览...", 80);
            browse.Left = 586;
            browse.Top = 143;
            browse.Click += (s, e) =>
            {
                using (var dialog = new FolderBrowserDialog())
                {
                    dialog.SelectedPath = _receiveInput.Text;
                    if (dialog.ShowDialog(this) == DialogResult.OK) _receiveInput.Text = dialog.SelectedPath;
                }
            };
            card.Controls.Add(browse);

            _bleEnabled = new CheckBox
            {
                Text = "启用 BLE 蓝牙备用通道",
                Left = 18,
                Top = 188,
                AutoSize = true,
                Checked = _controller.Settings.BleEnabled
            };
            card.Controls.Add(_bleEnabled);

            _minimizeTray = new CheckBox
            {
                Text = "关闭窗口时最小化到托盘（最小化按钮仍保留任务栏）",
                Left = 18,
                Top = 216,
                AutoSize = true,
                Checked = _controller.Settings.MinimizeToTray
            };
            card.Controls.Add(_minimizeTray);

            _runAtStartup = new CheckBox
            {
                Text = "Windows 登录时自动启动（最小化到托盘）",
                Left = 18,
                Top = 244,
                AutoSize = true,
                Checked = _controller.Settings.RunAtStartup
            };
            card.Controls.Add(_runAtStartup);

            _showLinkPage = new CheckBox
            {
                Text = "显示“互联”页（手机连接、剪贴板文本和文件传输）",
                Left = 18,
                Top = 272,
                AutoSize = true,
                Checked = _controller.Settings.ShowLinkPage
            };
            card.Controls.Add(_showLinkPage);

            _acrylicBlur = new CheckBox
            {
                Text = "增强玻璃质感（更明显的磨砂背景，实验功能）",
                Left = 18,
                Top = 300,
                AutoSize = true,
                Checked = _controller.Settings.AcrylicBlur
            };
            card.Controls.Add(_acrylicBlur);

            var save = ActionButton("保存并应用", 140);
            save.Left = 18;
            save.Top = 338;
            save.Click += (s, e) => ApplySettings();
            card.Controls.Add(save);

            var restart = SmallButton("恢复默认设置", 130);
            restart.Left = 170;
            restart.Top = 338;
            restart.Click += (s, e) =>
            {
                if (MessageBox.Show(this, "恢复端口、同步和界面设置默认值？配对设备不会被删除。", "恢复默认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                _controller.Settings.Port = Protocol.DefaultPort;
                _controller.Settings.ReceiveFolder = AppPaths.DefaultReceiveFolder;
                _controller.Settings.AutoClipboardSync = false;
                _controller.Settings.AutoClipboardPush = false;
                _controller.Settings.BleEnabled = true;
                _controller.Settings.MinimizeToTray = true;
                _controller.Settings.ShowLinkPage = true;
                _controller.Settings.RunAtStartup = false;
                _controller.Settings.AcrylicBlur = false;
                _controller.SaveSettings();
                ApplyGlassStyle(false);
                LoadSettingsToUi();
                ApplyLinkVisibility();
                RestartIfRunning("设置已恢复");
            };
            card.Controls.Add(restart);
            AddCard(page, card);

            var logCard = NewCard(310);
            var logBody = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 8, 10, 8) };
            _logBox = new WheelTextBox
            {
                ScrollPage = page,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                WordWrap = true,
                BackColor = Color.FromArgb(17, 24, 39),
                ForeColor = Color.FromArgb(209, 213, 219),
                Font = new Font("Consolas", 9F),
                BorderStyle = BorderStyle.None,
                Dock = DockStyle.Fill
            };
            logBody.Controls.Add(_logBox);

            var logBottom = new Panel { Dock = DockStyle.Bottom, Height = 48, Padding = new Padding(18, 6, 18, 6) };
            var clearLog = SmallButton("清空日志", 100);
            clearLog.Left = 0;
            clearLog.Top = 8;
            clearLog.Click += (s, e) => _logBox.Clear();
            logBottom.Controls.Add(clearLog);

            logCard.Controls.Add(logBody);
            logCard.Controls.Add(logBottom);
            var logTitle = NewTitle("运行日志");
            logTitle.AutoSize = false;
            logTitle.Dock = DockStyle.Top;
            logTitle.Height = 46;
            logTitle.TextAlign = ContentAlignment.MiddleLeft;
            logTitle.Padding = new Padding(18, 0, 0, 0);
            logCard.Controls.Add(logTitle);
            AddCard(page, logCard);
            return page;
        }

        private Panel BuildAboutPage()
        {
            var page = NewScrollPage();

            var about = NewCard(268);
            about.Controls.Add(NewTitle("关于 KeyDeck"));
            var ver = new Label
            {
                Text = "KeyDeck " + Protocol.Version,
                ForeColor = TextColor,
                Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
                AutoSize = true,
                Left = 18,
                Top = 64
            };
            about.Controls.Add(ver);
            var dir = new Label
            {
                Text = "日志目录：" + AppPaths.DataDir,
                ForeColor = Muted,
                AutoSize = false,
                Left = 18,
                Top = 100,
                Width = 660,
                Height = 22
            };
            about.Controls.Add(dir);
            var openDir = SmallButton("打开日志目录", 130);
            openDir.Left = 18;
            openDir.Top = 138;
            openDir.Click += (s, e) =>
            {
                try { Process.Start("explorer.exe", "\"" + AppPaths.DataDir + "\""); } catch { }
            };
            about.Controls.Add(openDir);
            var checkUpdate = SmallButton("检测更新", 110);
            checkUpdate.Left = 158;
            checkUpdate.Top = 138;
            checkUpdate.Click += (s, e) => CheckForUpdates();
            about.Controls.Add(checkUpdate);
            var exitApp = SmallButton("退出程序", 100);
            exitApp.Left = 278;
            exitApp.Top = 138;
            exitApp.Click += (s, e) => { _reallyExit = true; Close(); };
            about.Controls.Add(exitApp);
            about.Controls.Add(new Label
            {
                Text = "问题反馈 / 意见反馈：Sandy.feedback@outlook.com",
                ForeColor = Muted,
                AutoSize = true,
                Left = 18,
                Top = 194
            });
            var copyMail = SmallButton("复制邮箱", 96);
            copyMail.Left = 470;
            copyMail.Top = 186;
            copyMail.Click += async (s, e) =>
            {
                if (_controller.Clipboard == null) { SetTransientStatus("剪贴板服务未启动"); return; }
                try
                {
                    await _controller.Clipboard.SetTextAsync("Sandy.feedback@outlook.com");
                    SetTransientStatus("反馈邮箱已复制");
                }
                catch (Exception ex) { SetTransientStatus("复制失败：" + ex.Message); }
            };
            about.Controls.Add(copyMail);
            AddCard(page, about);

            var support = NewCard(0);
            support.Controls.Add(NewTitle("支持作者"));
            var note = new Label
            {
                Text = "如果 KeyDeck 对你有帮助，可以自愿赞助作者。费用将用于后续优化与开发新应用；不赞助也不影响任何功能的使用。",
                ForeColor = Muted,
                AutoSize = true,
                MaximumSize = new Size(660, 0),
                Left = 18,
                Top = 62
            };
            support.Controls.Add(note);
            var sponsor = ActionButton("支持作者", 140);
            sponsor.Left = 18;
            sponsor.Top = note.Bottom + 14;
            sponsor.Click += (s, e) => ShowSponsorDialog();
            support.Controls.Add(sponsor);
            var supportHint = new Label
            {
                Text = "赞助完全自愿，感谢每一份支持。",
                ForeColor = Muted,
                AutoSize = true,
                Left = 18,
                Top = sponsor.Bottom + 12
            };
            support.Controls.Add(supportHint);
            support.Height = supportHint.Bottom + 20;
            AddCard(page, support);

            return page;
        }

        private void ShowSponsorDialog()
        {
            using (var form = new Form
            {
                Text = "支持作者",
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                ClientSize = new Size(470, 520),
                BackColor = Bg,
                Font = new Font("Microsoft YaHei UI", 9F),
                AutoScaleMode = AutoScaleMode.Dpi,
                AutoScaleDimensions = new SizeF(96F, 96F)
            })
            {
                form.Controls.Add(new Label
                {
                    Text = "自愿赞助，感谢支持",
                    Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold),
                    ForeColor = TextColor,
                    AutoSize = true,
                    Left = 22,
                    Top = 14
                });

                Image introImage = LoadSponsorImage("sponsor_intro.png");
                var intro = new PictureBox
                {
                    Left = 125,
                    Top = 54,
                    Width = 220,
                    Height = 220,
                    SizeMode = PictureBoxSizeMode.Zoom,
                    BackColor = Color.White,
                    Image = introImage
                };
                if (introImage != null) form.Controls.Add(intro);

                var codes = new Panel
                {
                    Left = 0,
                    Top = 92,
                    Width = 470,
                    Height = 270,
                    Visible = introImage == null
                };
                var wxLabel = new Label
                {
                    Text = "微信",
                    Left = 45,
                    Top = 186,
                    Width = 170,
                    Height = 22,
                    TextAlign = ContentAlignment.MiddleCenter,
                    ForeColor = Muted,
                    Visible = introImage == null
                };
                var aliLabel = new Label
                {
                    Text = "支付宝",
                    Left = 255,
                    Top = 186,
                    Width = 170,
                    Height = 22,
                    TextAlign = ContentAlignment.MiddleCenter,
                    ForeColor = Muted,
                    Visible = introImage == null
                };
                var wxQr = new FadePictureBox
                {
                    Left = 45,
                    Top = 8,
                    Width = 170,
                    Height = 170,
                    Opacity = introImage == null ? 1f : 0f,
                    Picture = LoadSponsorImage("sponsor_wechat.png")
                };
                var aliQr = new FadePictureBox
                {
                    Left = 255,
                    Top = 8,
                    Width = 170,
                    Height = 170,
                    Opacity = introImage == null ? 1f : 0f,
                    Picture = LoadSponsorImage("sponsor_alipay.png")
                };
                codes.Controls.Add(wxLabel);
                codes.Controls.Add(aliLabel);
                codes.Controls.Add(wxQr);
                codes.Controls.Add(aliQr);
                form.Controls.Add(codes);

                form.Controls.Add(new Label
                {
                    Text = "扫码赞助，完全自愿。费用用于后续优化与开发新应用，不赞助也不影响任何功能的使用。",
                    ForeColor = Muted,
                    AutoSize = false,
                    Left = 22,
                    Top = 372,
                    Width = 426,
                    Height = 44
                });

                var close = new Button
                {
                    Text = "关闭",
                    Left = 368,
                    Top = 468,
                    Width = 80,
                    Height = 30,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Color.FromArgb(241, 245, 249),
                    ForeColor = TextColor,
                    DialogResult = DialogResult.OK
                };
                close.FlatAppearance.BorderColor = Line;
                form.Controls.Add(close);
                form.AcceptButton = close;
                form.CancelButton = close;

                Timer delay = null;
                Timer shrink = null;
                Timer fade = null;
                if (introImage != null)
                {
                    var from = intro.Bounds;
                    var to = new Rectangle(378, 10, 70, 70);
                    long started = 0;
                    shrink = new Timer { Interval = 16 };
                    Action startFade = () =>
                    {
                        codes.Visible = true;
                        long fadeStarted = Environment.TickCount;
                        fade = new Timer { Interval = 30 };
                        fade.Tick += (s, e) =>
                        {
                            float progress = (float)Math.Min(1.0, (Environment.TickCount - fadeStarted) / 460.0);
                            float eased = progress * progress * (3f - 2f * progress);
                            wxQr.Opacity = eased;
                            aliQr.Opacity = eased;
                            wxQr.Invalidate();
                            aliQr.Invalidate();
                            if (progress >= 1f)
                            {
                                fade.Stop();
                                wxLabel.Visible = true;
                                aliLabel.Visible = true;
                            }
                        };
                        fade.Start();
                    };
                    shrink.Tick += (s, e) =>
                    {
                        double t = Math.Min(1.0, (Environment.TickCount - started) / 620.0);
                        double k = t < 0.5 ? 2 * t * t : 1 - Math.Pow(-2 * t + 2, 2) / 2; // easeInOutQuad
                        intro.Bounds = new Rectangle(
                            (int)Math.Round(from.Left + (to.Left - from.Left) * k),
                            (int)Math.Round(from.Top + (to.Top - from.Top) * k),
                            (int)Math.Round(from.Width + (to.Width - from.Width) * k),
                            (int)Math.Round(from.Height + (to.Height - from.Height) * k));
                        if (t >= 1.0)
                        {
                            shrink.Stop();
                            startFade();
                        }
                    };
                    delay = new Timer { Interval = 1000 };
                    delay.Tick += (s, e) =>
                    {
                        delay.Stop();
                        started = Environment.TickCount;
                        shrink.Start();
                    };
                    delay.Start();
                }
                form.FormClosed += (s, e) =>
                {
                    try { if (delay != null) delay.Dispose(); } catch { }
                    try { if (shrink != null) shrink.Dispose(); } catch { }
                    try { if (fade != null) fade.Dispose(); } catch { }
                    try { if (intro.Image != null) intro.Image.Dispose(); } catch { }
                    try { if (wxQr.Picture != null) wxQr.Picture.Dispose(); } catch { }
                    try { if (aliQr.Picture != null) aliQr.Picture.Dispose(); } catch { }
                };
                form.ShowDialog(this);
            }
        }

        private static Image LoadSponsorImage(string fileName)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string dir in new[] { System.IO.Path.Combine(baseDir, "assets"), baseDir })
            {
                try
                {
                    string path = System.IO.Path.Combine(dir, fileName);
                    if (System.IO.File.Exists(path)) return new Bitmap(path);
                }
                catch { }
            }
            return null;
        }

        private Panel NewScrollPage()
        {
            var page = new AcrylicPanel { AutoScroll = true, Padding = new Padding(0) };
            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                ColumnCount = 1,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            page.Controls.Add(table);
            page.Resize += (s, e) =>
            {
                // AutoScroll panels can lag one layout pass behind when the
                // vertical scrollbar appears/disappears; keep the auto-sized
                // table at the exact client width so cards never sit in a
                // half-laid-out state after maximizing.
                int width = page.ClientSize.Width;
                if (width > 0 && table.Width != width)
                {
                    table.SuspendLayout();
                    table.Width = width;
                    table.ResumeLayout(true);
                }
            };
            return page;
        }

        private void AddCard(Panel page, Panel card)
        {
            var table = page.Controls.OfType<TableLayoutPanel>().FirstOrDefault();
            if (table == null)
            {
                page.Controls.Add(card);
                return;
            }
            card.Dock = DockStyle.Top;
            card.Margin = new Padding(0, 0, 0, 14);
            table.RowCount = table.RowStyles.Count + 1;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(card, 0, table.RowCount - 1);
        }

        private static void MakeLabelsTransparent(Control root)
        {
            foreach (Control child in root.Controls)
            {
                if (child is Label || child is CheckBox) child.BackColor = Color.Transparent;
                MakeLabelsTransparent(child);
            }
        }

        private Panel NewCard(int height)
        {
            return new GlassPanel
            {
                Height = height,
                FillTop = Theme.CardTop,
                FillBottom = Theme.CardTop,
                BorderColor = Theme.CardBorder,
                Padding = new Padding(18),
                Margin = new Padding(0, 0, 0, 14)
            };
        }

        private Label NewTitle(string text)
        {
            return new Label
            {
                Text = text,
                Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold),
                ForeColor = TextColor,
                AutoSize = true,
                Left = 18,
                Top = 16
            };
        }

        private Label NewMuted(string text, int left, int top, int width)
        {
            return new Label
            {
                Text = text,
                ForeColor = Muted,
                AutoSize = false,
                Left = left,
                Top = top,
                Width = width,
                Height = 22
            };
        }

        private Button SmallButton(string text, int width)
        {
            var button = new Button
            {
                Text = text,
                Width = width,
                Height = 32,
                FlatStyle = FlatStyle.Flat,
                BackColor = Theme.ButtonFace,
                ForeColor = TextColor,
                Cursor = Cursors.Hand,
                Font = new Font("Microsoft YaHei UI", 9F)
            };
            button.FlatAppearance.BorderColor = Theme.ButtonBorder;
            button.FlatAppearance.BorderSize = 1;
            return button;
        }

        private Button ActionButton(string text, int width)
        {
            var button = new Button
            {
                Text = text,
                Width = width,
                Height = 38,
                FlatStyle = FlatStyle.Flat,
                BackColor = Accent,
                ForeColor = Color.White,
                Cursor = Cursors.Hand,
                Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold)
            };
            button.FlatAppearance.BorderSize = 0;
            return button;
        }

        private ListView NewListView()
        {
            var list = new WheelListView
            {
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                BorderStyle = BorderStyle.None,
                BackColor = CardBg,
                ForeColor = TextColor,
                Font = new Font("Microsoft YaHei UI", 9F),
                HeaderStyle = ColumnHeaderStyle.Nonclickable
            };
            // A dummy image list gives the rows a comfortable height for Chinese text.
            list.SmallImageList = new ImageList { ImageSize = new Size(1, 25) };
            list.HandleCreated += (s, e) => Theme.DarkenScrollbars(list);
            list.OwnerDraw = true;
            list.DrawColumnHeader += (s, e) =>
            {
                e.DrawDefault = false;
                using (var brush = new SolidBrush(Color.FromArgb(241, 245, 249)))
                    e.Graphics.FillRectangle(brush, e.Bounds);
                using (var pen = new Pen(Line))
                    e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, list.Font, e.Bounds,
                    TextColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            };
            list.DrawItem += (s, e) => { };
            list.DrawSubItem += (s, e) =>
            {
                if (ReferenceEquals(list, _hotkeysList) && e.ColumnIndex == 0)
                {
                    DrawHotkeyToggle(e);
                    return;
                }
                e.DrawDefault = true;
            };
            list.Resize += (s, e) =>
            {
                if (list.Columns.Count == 0) return;
                int used = 0;
                for (int i = 0; i < list.Columns.Count - 1; i++) used += list.Columns[i].Width;
                int width = list.ClientSize.Width - used - 4;
                if (width > 80) list.Columns[list.Columns.Count - 1].Width = width;
            };
            return list;
        }

        private static int ColumnAt(ListView list, int x)
        {
            int left = 0;
            for (int i = 0; i < list.Columns.Count; i++)
            {
                int width = list.Columns[i].Width;
                if (x >= left && x < left + width) return i;
                left += width;
            }
            return -1;
        }

        private void DrawHotkeyToggle(DrawListViewSubItemEventArgs e)
        {
            var binding = e.Item.Tag as HotkeyBinding;
            bool on = binding != null && binding.Enabled;
            var g = e.Graphics;
            using (var bg = new SolidBrush(CardBg))
                g.FillRectangle(bg, e.Bounds);
            int w = 46;
            int h = 20;
            int x = e.Bounds.Left + Math.Max(4, (e.Bounds.Width - w) / 2);
            int y = e.Bounds.Top + Math.Max(0, (e.Bounds.Height - h) / 2);
            var track = new Rectangle(x, y, w, h);
            using (var path = RoundedPath(track, h / 2))
            using (var brush = new SolidBrush(on ? Accent : Color.FromArgb(203, 213, 225)))
                g.FillPath(brush, path);
            int knob = 16;
            int knobX = on ? x + w - knob - 2 : x + 2;
            using (var knobBrush = new SolidBrush(Color.White))
                g.FillEllipse(knobBrush, knobX, y + 2, knob, knob);
            TextRenderer.DrawText(g, on ? "开" : "关",
                new Font("Microsoft YaHei UI", 7F, FontStyle.Bold),
                new Rectangle(on ? x + 3 : x + w - 18, y, 15, h),
                on ? Color.White : Color.FromArgb(71, 85, 105),
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        }

        private static GraphicsPath RoundedPath(Rectangle rect, int radius)
        {
            int d = Math.Max(2, radius * 2);
            var path = new GraphicsPath();
            path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void BuildTray()
        {
            try
            {
                _tray = new NotifyIcon
                {
                    Icon = Icon ?? SystemIcons.Application,
                    Text = "KeyDeck - 右键可退出",
                    Visible = true
                };
                var menu = new ContextMenuStrip();
                menu.Items.Add("显示 KeyDeck", null, (s, e) => ShowFromTray());
                menu.Items.Add("发送电脑剪贴板", null, async (s, e) => await SendComputerClipboardAsync());
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("退出 KeyDeck", null, (s, e) =>
                {
                    _reallyExit = true;
                    Close();
                });
                _tray.ContextMenuStrip = menu;
                _tray.DoubleClick += (s, e) => ShowFromTray();
                Log.Info("托盘图标已创建（右键可退出）");
            }
            catch (Exception ex)
            {
                _tray = null;
                Log.Warn("托盘图标创建失败: " + ex.Message);
            }
        }

        private void OnShown(object sender, EventArgs e)
        {
            bool started = false;
            if (AppPaths.IsFallbackDataDir)
            {
                Log.Warn("程序运行在受限环境，数据目录改为 " + AppPaths.DataDir
                    + "；托盘和启动浏览器/应用可能被系统拦截。请把 exe 复制到桌面后从资源管理器运行。");
                MessageBox.Show(this,
                    "KeyDeck 当前运行在受限环境中（无法写入 AppData）。\n\n"
                    + "这会导致 Windows 托盘图标、打开浏览器和启动其他应用被系统拦截。\n\n"
                    + "请把 KeyDeck.exe 复制到桌面或普通文件夹，然后从资源管理器双击运行。",
                    "KeyDeck 运行环境提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if (_tray != null) _tray.Visible = true;
            ApplyGlassStyle(_controller.Settings.AcrylicBlur);
            try
            {
                _controller.Start();
                started = true;
            }
            catch (Exception ex)
            {
                Log.Error("服务启动失败: " + ex.Message);
                MessageBox.Show(this, "服务启动失败：\n" + ex.Message
                    + "\n\n请打开“设置 → 运行日志”查看原因。常见原因是端口被占用，或防火墙/安全软件阻止程序监听。", "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            // Global hotkeys are a local feature and must work even if the phone service failed.
            ApplyHotkeys();
            ShowChangelogIfNeeded();
            if (started && _startMinimized && _tray != null)
            {
                BeginInvoke(new Action(() =>
                {
                    Hide();
                }));
            }
            RefreshState();
        }

        private void ShowChangelogIfNeeded()
        {
            if (string.Equals(_controller.Settings.LastSeenVersion, Protocol.Version,
                StringComparison.OrdinalIgnoreCase)) return;
            _controller.Settings.LastSeenVersion = Protocol.Version;
            _controller.SaveSettings();
            MessageBox.Show(this,
                "KeyDeck 已更新到 " + Protocol.Version + "\n\n"
                + "本次更新：\n"
                + "· 修复禁用快捷键保存时的误报，写入剪贴板与粘贴动作拆分\n"
                + "· 恢复 ctrl+alt+ 默认组合键，保存时提示补全\n"
                + "· 快捷键动作卡片支持拖动、自动滚动和插入位置线\n"
                + "· 修复手机切换后台后跳回输入框、编辑弹层高度与输入法遮挡\n"
                + "· 电脑发送文本同步到手机文本框\n"
                + "· 网页端免配对自动重连、手动接收文本和分块上传\n"
                + "· 快捷键循环检测与“防循环卡死”保护；最小化到托盘不弹通知",
                "KeyDeck 更新内容", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnFormResize(object sender, EventArgs e)
        {
            // Keep the taskbar button on minimize. Closing the window is what hides to tray.
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!_reallyExit && _controller.Settings.MinimizeToTray && _tray != null &&
                e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
        }

        private void OnFormClosed(object sender, FormClosedEventArgs e)
        {
            _refresh.Stop();
            if (_pairRotateTimer != null) _pairRotateTimer.Stop();
            if (_resizeRepaintTimer != null) _resizeRepaintTimer.Stop();
            foreach (int id in _registeredHotkeys.Keys.ToList())
            {
                try { UnregisterHotKey(Handle, id); } catch { }
            }
            _registeredHotkeys.Clear();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            try { if (_navFontNormal != null) _navFontNormal.Dispose(); } catch { }
            try { if (_navFontBold != null) _navFontBold.Dispose(); } catch { }
            _controller.Dispose();
        }

        internal void ShowFromTray()
        {
            if (_tray != null) _tray.Visible = true;
            Show();
            ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        internal void SelectPageForTest(int index)
        {
            SelectPage(index);
        }

        private void SelectPage(int index)
        {
            if (index < 0 || index >= _pages.Count) return;
            if (index == 1 && !_controller.Settings.ShowLinkPage) return;
            _currentPage = index;
            for (int i = 0; i < _pages.Count; i++) _pages[i].Visible = i == index;
            for (int i = 0; i < _navButtons.Count; i++)
            {
                bool selected = i == index;
                _navButtons[i].BackColor = selected
                    ? (Theme.StrongGlass ? Theme.NavActiveStrong : Theme.NavActive)
                    : (Theme.StrongGlass ? Theme.ChromeStrong : Theme.Chrome);
                _navButtons[i].ForeColor = selected ? Accent : TextColor;
                _navButtons[i].Font = selected ? _navFontBold : _navFontNormal;
            }
        }

        private void ApplyLinkVisibility()
        {
            if (_navButtons.Count < 2 || _pages.Count < 2) return;
            bool show = _controller.Settings.ShowLinkPage;
            _navButtons[1].Visible = show;
            _pages[1].Visible = show && _currentPage == 1;
            int top = 6;
            for (int i = 0; i < _navButtons.Count; i++)
            {
                if (!_navButtons[i].Visible) continue;
                _navButtons[i].Top = top;
                top += 50;
            }
            if (!show && _currentPage == 1) SelectPage(0);
        }

        private void RefreshState()
        {
            if (_refreshing) return;
            _refreshing = true;
            try
            {
                bool running = _controller.IsRunning && _controller.Server != null;
                var peers = running ? _controller.Server.Peers : new List<IPeer>();

                _statusDot.ForeColor = running ? Green : Red;
                _statusText.Text = running ? "服务运行中" : "服务已停止";
                _headerPeerCount.Text = peers.Count == 0 ? "暂无手机连接" : peers.Count + " 台手机已连接";
                _serviceStatus.Text = running ? "● 运行中 · 端口 " + _controller.Settings.Port : "● 已停止";
                _serviceStatus.ForeColor = running ? Green : Red;
                if (_serviceButton != null) _serviceButton.Text = running ? "停止服务" : "启动服务";

                if (_ipCache == null || (DateTime.UtcNow - _ipCacheUtc).TotalSeconds >= 5)
                {
                    _ipCache = LinkServer.LocalIPv4Addresses();
                    _ipCacheUtc = DateTime.UtcNow;
                }
                var ips = _ipCache;
                _ipLabel.Text = ips.Count == 0 ? "本机地址: 未检测到局域网 IP" : "本机地址: " + string.Join("    ", ips);
                _bottomLeft.Text = ips.Count == 0 ? "本机地址: -" : "本机地址: " + ips[0];
                if (_controller.ApkShare != null && _controller.ApkShare.IsRunning && ips.Count > 0)
                    _installLabel.Text = "安装 APK：http://" + ips[0] + ":" + ApkShareServer.Port;
                else if (_controller.ApkShare != null && _controller.ApkShare.IsRunning)
                    _installLabel.Text = "安装 APK：连接 Wi-Fi 后访问电脑 IP:" + ApkShareServer.Port;
                else
                    _installLabel.Text = "安装 APK：把 KeyDeck-android.apk 放到程序目录";
                _pairCodeLabel.Text = FormatPairCode(_controller.Settings.PairCode);
                UpdatePairQr(ips);
                _requirePairing.Checked = _controller.Settings.RequirePairing;

                string signature = string.Join("|", peers.Select(p => p.Key + p.ConnectedUtc.Ticks).ToArray());
                if (signature != _peerSignature)
                {
                    _peerSignature = signature;
                    RefreshPeerList(peers);
                }
                RefreshPairedList(false);
            }
            finally
            {
                _refreshing = false;
            }
        }

        private void RefreshPeerList(List<IPeer> peers)
        {
            if (_peersList == null) return;
            _peersList.BeginUpdate();
            try
            {
                _peersList.Items.Clear();
                foreach (var peer in peers)
                {
                    var item = new ListViewItem(peer.DeviceName);
                    item.SubItems.Add(peer.Channel);
                    item.SubItems.Add(peer.Address);
                    item.SubItems.Add(peer.ConnectedUtc.ToLocalTime().ToString("HH:mm:ss"));
                    _peersList.Items.Add(item);
                }
            }
            finally { _peersList.EndUpdate(); }
        }

        private void RefreshPairedList(bool force)
        {
            if (_pairedList == null) return;
            var all = _controller.Pairs.All();
            string signature = string.Join("|", all.Select(d => d.DeviceId + d.LastSeenUtc.Ticks).ToArray());
            if (!force && signature == _pairedSignature) return;
            _pairedSignature = signature;
            _pairedList.BeginUpdate();
            try
            {
                _pairedList.Items.Clear();
                foreach (var device in all)
                {
                    var item = new ListViewItem(string.IsNullOrEmpty(device.Name) ? device.DeviceId : device.Name);
                    item.SubItems.Add(device.LastSeenUtc == DateTime.MinValue ? "-" : device.LastSeenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                    item.SubItems.Add(device.LastAddress ?? "-");
                    item.Tag = device;
                    _pairedList.Items.Add(item);
                }
            }
            finally { _pairedList.EndUpdate(); }
        }

        private void UpdatePairQr(System.Collections.Generic.List<string> ips)
        {
            if (_pairQr == null) return;
            if (ips == null || ips.Count == 0 || !_controller.Settings.ShowLinkPage)
            {
                _pairQrPayload = null;
                var oldImage = _pairQr.Image;
                _pairQr.Image = null;
                if (oldImage != null) oldImage.Dispose();
                _pairQr.Visible = false;
                return;
            }
            string host = ips[0];
            bool webMode = string.Equals(_controller.Settings.DefaultConnectMode, "web", StringComparison.OrdinalIgnoreCase);
            string payload = webMode
                ? "http://" + host + ":" + WebRemoteServer.Port + "/"
                : "keydeck://pair?host=" + Uri.EscapeDataString(host)
                    + "&port=" + _controller.Settings.Port
                    + "&code=" + Uri.EscapeDataString(_controller.Settings.PairCode)
                    + "&name=" + Uri.EscapeDataString(_controller.Settings.ServerName ?? "PC");
            if (payload == _pairQrPayload && _pairQr.Image != null)
            {
                _pairQr.Visible = true;
                return;
            }
            var image = PairingQr.Create(payload, 5);
            if (image == null)
            {
                _pairQr.Visible = false;
                return;
            }
            _pairQrPayload = payload;
            var old = _pairQr.Image;
            _pairQr.Image = image;
            if (old != null) old.Dispose();
            _pairQr.Visible = true;
        }

        private static string FormatPairCode(string code)
        {
            if (string.IsNullOrEmpty(code) || code.Length != 6) return code ?? "------";
            return code.Substring(0, 3) + " " + code.Substring(3);
        }

        private void OnPeersChanged()
        {
            if (IsDisposed) return;
            try { BeginInvoke(new Action(RefreshState)); } catch { }
        }

        private void OnLogReceived(string line)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (_logBox == null) return;
                    _logBox.AppendText(line + Environment.NewLine);
                    if (_logBox.Lines.Length > 2500)
                    {
                        var lines = _logBox.Lines;
                        _logBox.Text = string.Join(Environment.NewLine, lines.Skip(lines.Length - 2000).ToArray());
                    }
                }));
            }
            catch { }
        }

        private void OnTransferChanged(FileTransferInfo info)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (_progress != null)
                    {
                        int percent = info.Total <= 0 ? 0 : (int)Math.Min(100, info.Transferred * 100 / info.Total);
                        _progress.Value = Math.Max(0, Math.Min(100, percent));
                    }
                    if (_transferText != null)
                    {
                        string state = info.Failed ? "失败：" + info.Error : info.Done ? "完成" : "传输中";
                        _transferText.Text = (info.IsReceive ? "接收 " : "发送 ") + info.FileName + "  "
                            + Protocol.HumanSize(info.Transferred) + " / " + Protocol.HumanSize(info.Total) + "  " + state;
                    }
                    if (info.Done || info.Failed) AddFileHistory(info);
                }));
            }
            catch { }
        }

        private void AddFileHistory(FileTransferInfo info)
        {
            _transfers.Insert(0, new TransferRecord
            {
                Time = DateTime.Now,
                FileName = Path.GetFileName(info.FileName),
                Direction = info.IsReceive ? "接收" : "发送",
                FullPath = info.Path,
                Total = info.Total,
                Failed = info.Failed,
                Error = info.Error
            });
            if (_transfers.Count > 300) _transfers.RemoveRange(300, _transfers.Count - 300);
        }

        private void OnFileReceived(string path, string peer)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_tray != null)
                            _tray.ShowBalloonTip(1600, "文件接收成功", peer + " 发送了 " + Path.GetFileName(path), ToolTipIcon.Info);
                    }
                    catch { }
                    try { Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { }
                }));
            }
            catch { }
        }

        private void OnClipboardFromPhone(string text)
        {
            _lastClipboard = text ?? string.Empty;
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    SetTransientStatus("已收到手机文本 (" + _lastClipboard.Length + " 字符)");
                }));
            }
            catch { }
        }

        private void OnPhoneTextReceived(string text)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (_textTransfer != null) _textTransfer.Text = text ?? string.Empty;
                    SetTransientStatus("已读取手机文本");
                }));
            }
            catch { }
        }

        private async Task SendComputerClipboardAsync()
        {
            try
            {
                if (!EnsureClipboard()) return;
                if (_controller.Server == null) { SetTransientStatus("服务未启动，请先启动互联服务"); return; }
                string text = await _controller.Clipboard.GetTextAsync();
                if (string.IsNullOrEmpty(text))
                {
                    MessageBox.Show(this, "电脑剪贴板里没有文本。", "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                _controller.Server.BroadcastClipboard(text, true);
                SetTransientStatus("已发送电脑剪贴板 (" + text.Length + " 字符)");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "发送失败：\n" + ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async Task CopySelectionAsync()
        {
            try
            {
                if (!EnsureClipboard()) return;
                bool ok = await _controller.Clipboard.CopySelectionAsync();
                if (!ok)
                {
                    MessageBox.Show(this, "没有读到选中内容。请先在电脑上选中文字，再点这个按钮。", "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                string text = await _controller.Clipboard.GetTextAsync();
                _controller.Server.BroadcastClipboard(text, true);
                _lastClipboard = text;
                SetTransientStatus("已复制选中内容并发送 (" + text.Length + " 字符)");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "操作失败：\n" + ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async Task PasteLastClipboardAsync()
        {
            try
            {
                if (string.IsNullOrEmpty(_lastClipboard))
                {
                    MessageBox.Show(this, "还没有收到手机剪贴板内容。", "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                if (!EnsureClipboard()) return;
                await _controller.Clipboard.PasteTextAsync(_lastClipboard);
                SetTransientStatus("已粘贴手机剪贴板");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "粘贴失败：\n" + ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void OpenUrlOnPc()
        {
            string url = Prompt.Show(this, "在电脑打开网址", "网址（http / https）", "https://");
            if (string.IsNullOrWhiteSpace(url)) return;
            SendActionToPhone("open_url", url);
        }

        private void OpenAppOnPc()
        {
            string target = Prompt.Show(this, "在电脑打开应用", "应用名、exe 路径或协议，例如 notepad、calc、ms-settings:", "");
            if (string.IsNullOrWhiteSpace(target)) return;
            SendActionToPhone("open_app", target);
        }

        private void SendActionToPhone(string action, string arg)
        {
            var peer = _controller.Server == null ? null : _controller.Server.PrimaryPeer;
            if (peer == null)
            {
                MessageBox.Show(this, "还没有手机连接。请先在手机上连接 KeyDeck。", "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var message = new Dictionary<string, object>
            {
                { "type", "action" },
                { "id", "pc-" + Guid.NewGuid().ToString("N") },
                { "action", action },
                { "arg", arg }
            };
            var ignored = peer.SendAsync(message).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    try { BeginInvoke(new Action(() => SetTransientStatus("发送快捷动作失败"))); } catch { }
                }
            });
            SetTransientStatus("已发送快捷动作：" + action);
        }

        private async Task ChooseAndSendFileAsync()
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Title = "选择要发送到手机的文件";
                dialog.Multiselect = true;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                foreach (var file in dialog.FileNames) await SendFileAsync(file);
            }
        }

        private async Task SendFileAsync(string path)
        {
            try
            {
                if (_controller.Server == null || !_controller.Server.Peers.Any(p => p.SupportsFiles))
                {
                    MessageBox.Show(this, "还没有手机或网页端连接。", "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                int count = await _controller.Server.SendFileToAllAsync(path);
                SetTransientStatus("文件已发送给 " + count + " 个连接");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "发送文件失败：\n" + ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void OpenReceiveFolder()
        {
            try
            {
                Directory.CreateDirectory(_controller.Settings.ReceiveFolder);
                Process.Start("explorer.exe", "\"" + _controller.Settings.ReceiveFolder + "\"");
            }
            catch (Exception ex) { Log.Warn("打开文件夹失败: " + ex.Message); }
        }

        private bool EnsureClipboard()
        {
            if (_controller.Clipboard != null) return true;
            MessageBox.Show(this, "剪贴板服务尚未启动。", "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        private void AddFirewallRule()
        {
            try
            {
                string args = "advfirewall firewall add rule name=\"KeyDeck\" dir=in action=allow program=\"" +
                              Application.ExecutablePath + "\" enable=yes profile=any";
                var info = new ProcessStartInfo("netsh.exe", args) { UseShellExecute = true, Verb = "runas" };
                Process.Start(info);
                Log.Info("已请求管理员权限添加防火墙规则");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "添加防火墙规则失败：\n" + ex.Message + "\n\n也可以手动在 Windows 防火墙中允许 KeyDeck。",
                    "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ToggleService()
        {
            try
            {
                if (_controller.IsRunning)
                {
                    _controller.Stop();
                    SetTransientStatus("服务已停止");
                }
                else
                {
                    _controller.Start();
                    SetTransientStatus("服务已启动");
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "操作失败：\n" + ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            RefreshState();
        }

        private const string UpdateApiUrl = "https://api.github.com/repos/Sandy2157/KeyDeck/releases/latest";

        private sealed class ReleaseInfo
        {
            public string TagName { get; set; }
            public string Name { get; set; }
            public string Body { get; set; }
            public string HtmlUrl { get; set; }
        }

        private async void CheckForUpdates()
        {
            if (_updateBusy) return;
            _updateBusy = true;
            try
            {
                ReleaseInfo release;
                try
                {
                    release = await Task.Run(() => FetchLatestRelease(UpdateApiUrl));
                }
                catch (WebException wex)
                {
                    var response = wex.Response as HttpWebResponse;
                    int code = response == null ? 0 : (int)response.StatusCode;
                    if (response != null) response.Dispose();
                    if (code == 404)
                    {
                        MessageBox.Show(this,
                            "当前版本：" + Protocol.Version + "\n\n"
                            + "GitHub 上还没有可用的 Release（仓库可能仍是私人，或尚未发布版本）。\n"
                            + "发布 Release 后即可自动检测更新。",
                            "检测更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    else if (code == 0)
                    {
                        MessageBox.Show(this,
                            "无法连接 GitHub（网络、代理或 hosts 限制）。\n\n" + wex.Message,
                            "检测更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    else
                    {
                        MessageBox.Show(this, "检测更新失败（HTTP " + code + "）：\n" + wex.Message,
                            "检测更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    return;
                }

                string latest = (release.TagName ?? "").Trim();
                if (latest.StartsWith("v", StringComparison.OrdinalIgnoreCase)) latest = latest.Substring(1);
                if (string.IsNullOrEmpty(latest))
                {
                    MessageBox.Show(this, "GitHub 返回的版本号为空。", "检测更新",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                if (IsNewerVersion(latest, Protocol.Version))
                {
                    string notes = (release.Body ?? "").Trim();
                    if (notes.Length > 1500)
                    {
                        int cut = 1500;
                        if (char.IsHighSurrogate(notes[cut - 1])) cut--;
                        notes = notes.Substring(0, cut) + "…";
                    }
                    string text = "发现新版本 " + latest + "\n\n"
                        + (string.IsNullOrWhiteSpace(release.Name) ? "" : release.Name + "\n\n")
                        + (string.IsNullOrWhiteSpace(notes) ? "（该版本没有填写更新说明）" : notes)
                        + (string.IsNullOrWhiteSpace(release.HtmlUrl) ? "" : "\n\n发布页：" + release.HtmlUrl);
                    var result = MessageBox.Show(this, text + "\n\n是否打开发布页？", "检测更新",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                    if (result == DialogResult.Yes)
                    {
                        OpenHttpsUrl(release.HtmlUrl);
                    }
                }
                else
                {
                    MessageBox.Show(this, "当前已是最新版本 " + Protocol.Version + "（GitHub 最新：" + latest + "）。",
                        "检测更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "检测更新失败：\n" + ex.Message, "检测更新",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _updateBusy = false;
            }
        }

        private static ReleaseInfo FetchLatestRelease(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "KeyDeck/" + Protocol.Version;
            request.Accept = "application/vnd.github+json";
            request.Timeout = 10000;
            request.ReadWriteTimeout = 10000;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string json = reader.ReadToEnd();
                var obj = Json.ParseObject(json);
                if (obj == null) throw new InvalidDataException("GitHub 返回内容无法解析");
                return new ReleaseInfo
                {
                    TagName = Json.Str(obj, "tag_name"),
                    Name = Json.Str(obj, "name"),
                    Body = Json.Str(obj, "body"),
                    HtmlUrl = Json.Str(obj, "html_url")
                };
            }
        }

        private static bool IsNewerVersion(string candidate, string current)
        {
            Version a, b;
            if (TryParseVersion(candidate, out a) && TryParseVersion(current, out b))
                return a > b;
            return string.Compare(candidate, current, StringComparison.OrdinalIgnoreCase) > 0;
        }

        private static bool TryParseVersion(string text, out Version version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim();
            if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase)) text = text.Substring(1);
            int cut = text.IndexOfAny(new[] { '-', '+' });
            if (cut >= 0) text = text.Substring(0, cut);
            string[] parts = text.Split('.');
            if (parts.Length < 1 || parts.Length > 4) return false;
            int[] numbers = new int[4];
            for (int i = 0; i < parts.Length; i++)
            {
                int number;
                if (!int.TryParse(parts[i], out number) || number < 0) return false;
                numbers[i] = number;
            }
            // Missing components count as 0 so "1.0.0.0" equals "1.0.0".
            version = new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
            return true;
        }

        private static void OpenHttpsUrl(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return;
            try { Process.Start(uri.AbsoluteUri); } catch { }
        }

        private void ApplyGlassStyle(bool strong)
        {
            Theme.StrongGlass = strong;
            AcrylicEffects.Apply(this, strong);
            var chrome = strong ? Theme.ChromeStrong : Theme.Chrome;
            foreach (var panel in _chromePanels) panel.BackColor = chrome;
            for (int i = 0; i < _navButtons.Count; i++)
                _navButtons[i].BackColor = i == _currentPage
                    ? (strong ? Theme.NavActiveStrong : Theme.NavActive)
                    : chrome;
            foreach (var page in _pages) UpdateGlassPanels(page, strong);
            Invalidate(true);
        }

        private static void UpdateGlassPanels(Control root, bool strong)
        {
            foreach (Control child in root.Controls)
            {
                var glass = child as GlassPanel;
                if (glass != null)
                {
                    glass.FillTop = strong ? Theme.CardTopStrong : Theme.CardTop;
                    glass.FillBottom = glass.FillTop;
                    glass.BorderColor = strong ? Theme.CardBorderStrong : Theme.CardBorder;
                    glass.Invalidate();
                }
                var list = child as ListView;
                if (list != null)
                {
                    list.BackColor = strong ? Theme.CardTopStrong : Color.White;
                    list.Invalidate();
                }
                UpdateGlassPanels(child, strong);
            }
        }

        private void ApplySettings()
        {
            bool portChanged = (int)_portInput.Value != _controller.Settings.Port;
            bool bleChanged = _bleEnabled.Checked != _controller.Settings.BleEnabled;
            _controller.Settings.Port = (int)_portInput.Value;
            _controller.Settings.ReceiveFolder = string.IsNullOrWhiteSpace(_receiveInput.Text)
                ? AppPaths.DefaultReceiveFolder : _receiveInput.Text.Trim();
            _controller.Settings.AutoClipboardSync = false;
            _controller.Settings.AutoClipboardPush = false;
            _controller.Settings.BleEnabled = _bleEnabled.Checked;
            _controller.Settings.MinimizeToTray = _minimizeTray.Checked;
            _controller.Settings.ShowLinkPage = _showLinkPage.Checked;
            _controller.Settings.RunAtStartup = _runAtStartup.Checked;
            bool glassChanged = _controller.Settings.AcrylicBlur != _acrylicBlur.Checked;
            _controller.Settings.AcrylicBlur = _acrylicBlur.Checked;
            _controller.SaveSettings();
            if (glassChanged) ApplyGlassStyle(_controller.Settings.AcrylicBlur);
            ApplyLinkVisibility();
            string receiveNote = null;
            string requestedReceive = (_receiveInput.Text ?? "").Trim();
            if (!string.Equals(requestedReceive, _controller.Settings.ReceiveFolder, StringComparison.OrdinalIgnoreCase))
            {
                _receiveInput.Text = _controller.Settings.ReceiveFolder;
                receiveNote = "原接收文件夹不可写，已改用 " + _controller.Settings.ReceiveFolder;
            }
            if (bleChanged && _controller.IsRunning) _controller.RestartBle();
            if (portChanged)
                RestartIfRunning("端口已修改，服务已重启");
            else
                SetTransientStatus(receiveNote ?? (bleChanged ? "设置已保存，BLE 通道已更新" : "设置已保存"));
        }

        private void RestartIfRunning(string status)
        {
            if (!_controller.IsRunning)
            {
                SetTransientStatus(status);
                return;
            }
            try
            {
                _controller.Restart();
                SetTransientStatus(status);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "重启服务失败：\n" + ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void LoadSettingsToUi()
        {
            _portInput.Value = _controller.Settings.Port;
            _receiveInput.Text = _controller.Settings.ReceiveFolder;
            _bleEnabled.Checked = _controller.Settings.BleEnabled;
            _minimizeTray.Checked = _controller.Settings.MinimizeToTray;
            _showLinkPage.Checked = _controller.Settings.ShowLinkPage;
            _runAtStartup.Checked = _controller.Settings.RunAtStartup;
            if (_acrylicBlur != null) _acrylicBlur.Checked = _controller.Settings.AcrylicBlur;
        }

        private DateTime _transientUntil;
        private void PositionBottomRight()
        {
            if (_bottomRight == null || _bottomRight.Parent == null) return;
            _bottomRight.Left = Math.Max(160, _bottomRight.Parent.Width - _bottomRight.Width - 22);
        }

        private void SetTransientStatus(string text)
        {
            _bottomRight.Text = text;
            PositionBottomRight();
            _transientUntil = DateTime.UtcNow.AddSeconds(4);
            var timer = new Timer { Interval = 4200 };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                timer.Dispose();
                if (DateTime.UtcNow >= _transientUntil) _bottomRight.Text = "";
            };
            timer.Start();
        }

        private sealed class FadePictureBox : Control
        {
            public Image Picture;
            public float Opacity = 1f;

            public FadePictureBox()
            {
                DoubleBuffered = true;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
                BackColor = Color.White;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                if (Picture == null) return;
                var matrix = new ColorMatrix { Matrix33 = Math.Max(0f, Math.Min(1f, Opacity)) };
                using (var attributes = new ImageAttributes())
                {
                    attributes.SetColorMatrix(matrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                    var destination = new Rectangle(0, 0, Width, Height);
                    e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    e.Graphics.DrawImage(Picture, destination, 0, 0, Picture.Width, Picture.Height,
                        GraphicsUnit.Pixel, attributes);
                }
            }
        }

        private sealed class AcrylicPanel : Panel
        {
            private Bitmap _backdrop;
            private Size _backdropSize;
            private bool _backdropStrong;

            public AcrylicPanel()
            {
                DoubleBuffered = true;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
                if (_backdrop == null || _backdropSize != ClientSize || _backdropStrong != Theme.StrongGlass)
                {
                    var old = _backdrop;
                    _backdrop = new Bitmap(ClientSize.Width, ClientSize.Height);
                    using (var g = Graphics.FromImage(_backdrop))
                        Theme.PaintBackdrop(g, new Rectangle(0, 0, ClientSize.Width, ClientSize.Height));
                    _backdropSize = ClientSize;
                    _backdropStrong = Theme.StrongGlass;
                    if (old != null) old.Dispose();
                }
                e.Graphics.DrawImageUnscaled(_backdrop, 0, 0);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && _backdrop != null)
                {
                    _backdrop.Dispose();
                    _backdrop = null;
                }
                base.Dispose(disposing);
            }
        }

        private sealed class TransferRecord
        {
            public DateTime Time;
            public string FileName;
            public string Direction;
            public string FullPath;
            public long Total;
            public bool Failed;
            public string Error;
        }

        private sealed class Prompt : Form
        {
            private readonly TextBox _box;
            public string Value { get { return _box.Text.Trim(); } }

            private Prompt(string title, string label, string initial)
            {
                Text = title;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                StartPosition = FormStartPosition.CenterParent;
                MinimizeBox = false;
                MaximizeBox = false;
                ShowInTaskbar = false;
                ClientSize = new Size(520, 145);
                Font = new Font("Microsoft YaHei UI", 9F);

                var caption = new Label { Text = label, Left = 18, Top = 16, AutoSize = true };
                Controls.Add(caption);
                _box = new TextBox { Left = 18, Top = 42, Width = 480, Text = initial };
                Controls.Add(_box);
                var ok = new Button { Text = "确定", Left = 330, Top = 88, Width = 78, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "取消", Left = 420, Top = 88, Width = 78, DialogResult = DialogResult.Cancel };
                Controls.Add(ok);
                Controls.Add(cancel);
                AcceptButton = ok;
                CancelButton = cancel;
                Theme.Apply(this);
            }

            public static string Show(IWin32Window owner, string title, string label, string initial)
            {
                using (var dialog = new Prompt(title, label, initial))
                {
                    return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.Value : null;
                }
            }
        }
    }
}
