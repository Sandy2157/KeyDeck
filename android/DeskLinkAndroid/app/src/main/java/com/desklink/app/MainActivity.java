package com.desklink.app;

import android.Manifest;
import android.animation.Animator;
import android.animation.AnimatorListenerAdapter;
import android.animation.ValueAnimator;
import android.app.Activity;
import android.app.Dialog;
import android.app.DownloadManager;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.ServiceConnection;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.graphics.Rect;
import android.graphics.Typeface;
import android.graphics.drawable.ColorDrawable;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.os.Build;
import android.os.Bundle;
import android.os.IBinder;
import android.provider.Settings;
import android.text.InputType;
import android.text.method.ScrollingMovementMethod;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.FrameLayout;
import android.view.MotionEvent;
import android.view.ViewTreeObserver;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowManager;
import android.widget.EditText;
import android.widget.GridLayout;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.view.animation.AccelerateInterpolator;
import android.view.animation.DecelerateInterpolator;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;

public final class MainActivity extends Activity implements LinkService.Listener {
    private static final int REQUEST_FILE = 1001;
    private static final int REQUEST_SCAN = 1002;
    private ScrollView mainScroll;
    private int savedScrollY = -1;
    private int focusScrollY = -1;
    private ConnectivityManager.NetworkCallback networkCallback;
    private static final int C_BG = 0xFFF4F7FC;
    private static final int C_CARD = 0xFFFFFFFF;
    private static final int C_TEXT = 0xFF0F172A;
    private static final int C_MUTED = 0xFF64748B;
    private static final int C_ACCENT = 0xFF2563EB;
    private static final int C_ACCENT_SOFT = 0xFFEFF6FF;
    private static final int C_GREEN = 0xFF16A34A;
    private static final int C_RED = 0xFFDC2626;
    private static final int C_LINE = 0xFFE2E8F0;

    private LinkService service;
    private boolean bound;
    private TextView statusDot;
    private TextView statusTitle;
    private TextView statusDetail;
    private TextView networkBanner;
    private TextView connectButton;
    private TextView lastLabel;
    private GridLayout shortcutGrid;
    private TextView shortcutEmpty;
    private ProgressBar fileProgress;
    private TextView fileText;
    private EditText textTransferInput;
    private List<Shortcut> shortcuts;
    private DiscoveryClient discovery;
    private Dialog pairingSheet;
    private Dialog networkWarningDialog;
    private boolean pairingAwaitingResult;
    private boolean autoStopNoticeShown;
    private final Runnable networkPoll = new Runnable() {
        @Override public void run() {
            refreshNetworkBanner();
            if (networkBanner != null) networkBanner.postDelayed(this, 3000);
        }
    };

    private final ServiceConnection connection = new ServiceConnection() {
        @Override
        public void onServiceConnected(ComponentName name, IBinder binder) {
            service = ((LinkService.LocalBinder) binder).service();
            bound = true;
            service.setListener(MainActivity.this);
            updateLastLabel();
        }

        @Override
        public void onServiceDisconnected(ComponentName name) {
            bound = false;
            service = null;
        }
    };

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        Window window = getWindow();
        window.setStatusBarColor(C_BG);
        window.setNavigationBarColor(C_CARD);
        if (Build.VERSION.SDK_INT >= 23) {
            window.getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR);
        }
        buildUi();
        registerNetworkWatcher();
        requestRuntimePermissions();
        shortcuts = ShortcutStore.load(this);
        rebuildShortcuts();
        startAndBind();
    }

    @Override
    protected void onResume() {
        super.onResume();
        refreshNetworkBanner();
        if (networkBanner != null) networkBanner.postDelayed(networkPoll, 3000);
        if (savedScrollY >= 0 && mainScroll != null) {
            final int y = savedScrollY;
            mainScroll.postDelayed(() -> mainScroll.scrollTo(0, y), 180);
        }
        if (bound && service != null) {
            service.setListener(this);
            service.ensureConnected();
        }
    }

    @Override
    protected void onPause() {
        if (networkBanner != null) networkBanner.removeCallbacks(networkPoll);
        if (mainScroll != null) {
            savedScrollY = focusScrollY >= 0 ? focusScrollY : mainScroll.getScrollY();
            focusScrollY = -1;
        }
        View focused = getCurrentFocus();
        if (focused != null) focused.clearFocus();
        if (textTransferInput != null) textTransferInput.clearFocus();
        super.onPause();
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (!hasFocus) {
            View focused = getCurrentFocus();
            if (focused != null) focused.clearFocus();
        }
    }

    @Override
    protected void onDestroy() {
        if (networkCallback != null) {
            try { ((ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE))
                    .unregisterNetworkCallback(networkCallback); } catch (Exception ignored) { }
            networkCallback = null;
        }
        if (bound) {
            try {
                if (service != null) service.setListener(null);
                unbindService(connection);
            } catch (Exception ignored) {
            }
            bound = false;
        }
        if (discovery != null) discovery.stop();
        super.onDestroy();
    }

    private void startAndBind() {
        Intent intent = new Intent(this, LinkService.class).setAction(LinkService.ACTION_START);
        if (Build.VERSION.SDK_INT >= 26) startForegroundService(intent);
        else startService(intent);
        bindService(new Intent(this, LinkService.class), connection, Context.BIND_AUTO_CREATE);
    }

    private void buildUi() {
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setBackgroundColor(C_BG);
        setContentView(root);

        LinearLayout header = new LinearLayout(this);
        header.setOrientation(LinearLayout.HORIZONTAL);
        header.setGravity(Gravity.CENTER_VERTICAL);
        header.setPadding(dp(20), dp(14), dp(14), dp(10));
        root.addView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        LinearLayout titles = new LinearLayout(this);
        titles.setOrientation(LinearLayout.VERTICAL);
        header.addView(titles, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

        TextView title = new TextView(this);
        title.setText("KeyDeck");
        title.setTextColor(C_TEXT);
        title.setTextSize(23);
        title.setTypeface(Typeface.DEFAULT_BOLD);
        titles.addView(title);

        TextView subtitle = new TextView(this);
        subtitle.setText("电脑快捷键 · 手机远程控制");
        subtitle.setTextColor(C_MUTED);
        subtitle.setTextSize(12);
        subtitle.setPadding(0, dp(2), 0, 0);
        titles.addView(subtitle);

        TextView scanHeader = new TextView(this);
        scanHeader.setText("扫码");
        scanHeader.setTextSize(13);
        scanHeader.setTextColor(C_ACCENT);
        scanHeader.setGravity(Gravity.CENTER);
        scanHeader.setPadding(dp(10), dp(6), dp(8), dp(6));
        scanHeader.setOnClickListener(v -> openQrScanner());
        header.addView(scanHeader);

        ImageView settings = new ImageView(this);
        settings.setImageResource(R.drawable.ic_settings_gear);
        settings.setColorFilter(C_MUTED);
        settings.setContentDescription("设置");
        settings.setPadding(dp(12), dp(6), dp(12), dp(6));
        settings.setOnClickListener(v -> showSettings());
        header.addView(settings);

        networkBanner = new TextView(this);
        networkBanner.setTextColor(0xFF8A4B00);
        networkBanner.setBackgroundColor(0xFFFFF1D6);
        networkBanner.setTextSize(12);
        networkBanner.setPadding(dp(16), dp(9), dp(16), dp(9));
        networkBanner.setVisibility(View.GONE);
        networkBanner.setOnClickListener(v -> showInfoSheet("网络提醒",
                networkBanner.getText().toString() + "\n\n电脑与手机需要连接同一个 Wi-Fi；移动流量只能连接同一局域网内的设备，通常无法直连。"));
        root.addView(networkBanner, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        ScrollView scroll = new ScrollView(this);
        mainScroll = scroll;
        scroll.setFillViewport(true);
        scroll.setClipToPadding(false);
        scroll.setPadding(0, 0, 0, dp(20));

        root.addView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));

        LinearLayout content = new LinearLayout(this);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setPadding(dp(16), dp(4), dp(16), dp(18));
        scroll.addView(content, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        content.addView(buildShortcutCard());
        content.addView(buildConnectionCard());
        content.addView(buildFileCard());
    }

    private View buildConnectionCard() {
        LinearLayout card = card();
        card.setPadding(dp(18), dp(16), dp(18), dp(16));

        LinearLayout row = new LinearLayout(this);
        row.setGravity(Gravity.CENTER_VERTICAL);
        card.addView(row);

        statusDot = new TextView(this);
        statusDot.setText("●");
        statusDot.setTextSize(14);
        statusDot.setTextColor(C_MUTED);
        statusDot.setPadding(0, 0, dp(6), 0);
        row.addView(statusDot);

        statusTitle = new TextView(this);
        statusTitle.setText("未连接");
        statusTitle.setTextColor(C_TEXT);
        statusTitle.setTextSize(19);
        statusTitle.setTypeface(Typeface.DEFAULT_BOLD);
        row.addView(statusTitle);

        statusDetail = new TextView(this);
        statusDetail.setText("点击下方按钮连接电脑");
        statusDetail.setTextColor(C_MUTED);
        statusDetail.setTextSize(13);
        statusDetail.setPadding(0, dp(8), 0, dp(12));
        card.addView(statusDetail);

        TextView syncClip = new TextView(this);
        syncClip.setText("立即同步手机剪贴板到电脑");
        syncClip.setTextColor(C_ACCENT);
        syncClip.setTextSize(13);
        syncClip.setPadding(0, 0, 0, dp(10));
        syncClip.setOnClickListener(v -> {
            if (!requireService()) return;
            service.syncClipboardNow();
            toast("正在同步手机剪贴板…");
        });
        card.addView(syncClip);

        TextView manage = new TextView(this);
        manage.setText("连接设置管理  ›");
        manage.setTextColor(C_ACCENT);
        manage.setTextSize(13);
        manage.setPadding(0, 0, 0, dp(10));
        manage.setOnClickListener(v -> showSettings());
        card.addView(manage);

        connectButton = actionButton("连接电脑", true);
        connectButton.setOnClickListener(v -> {
            if (service == null) {
                toast("服务正在启动，请稍候");
                return;
            }
            String state = service.state();
            if (LinkService.STATE_CONNECTED.equals(state) || LinkService.STATE_CONNECTING.equals(state)
                    || LinkService.STATE_RECONNECTING.equals(state)) {
                service.disconnect();
            } else {
                showConnectDialog();
            }
        });
        card.addView(connectButton, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        TextView scan = actionButton("扫码连接（电脑二维码）", false);
        LinearLayout.LayoutParams scanLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        scanLp.topMargin = dp(8);
        scan.setOnClickListener(v -> openQrScanner());
        card.addView(scan, scanLp);

        lastLabel = new TextView(this);
        lastLabel.setTextColor(C_MUTED);
        lastLabel.setTextSize(12);
        lastLabel.setPadding(0, dp(10), 0, 0);
        card.addView(lastLabel);
        return withMargins(card);
    }

    private View buildClipboardCard() {
        LinearLayout card = card();
        card.setPadding(dp(18), dp(16), dp(18), dp(14));
        card.addView(cardTitle("剪贴板"));

        TextView tip = new TextView(this);
        tip.setText("手动同步，避免在后台偷偷读写。手机剪贴板超过 2 MiB 会拒绝发送。");
        tip.setTextColor(C_MUTED);
        tip.setTextSize(12);
        tip.setPadding(0, dp(6), 0, dp(12));
        card.addView(tip);

        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        card.addView(row);

        TextView pull = actionButton("拉取电脑剪贴板", true);
        pull.setOnClickListener(v -> {
            if (!requireService()) return;
            service.requestClipboard();
        });
        LinearLayout.LayoutParams p1 = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f);
        p1.setMargins(0, 0, dp(5), 0);
        row.addView(pull, p1);

        TextView push = actionButton("发送手机剪贴板", false);
        push.setOnClickListener(v -> {
            if (!requireService()) return;
            String text = readClipboard();
            if (text == null || text.isEmpty()) {
                toast("手机剪贴板没有文本");
                return;
            }
            service.sendClipboard(text, false);
        });
        LinearLayout.LayoutParams p2 = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f);
        p2.setMargins(dp(5), 0, 0, 0);
        row.addView(push, p2);

        TextView paste = actionButton("发送并粘贴到电脑", false);
        paste.setOnClickListener(v -> {
            if (!requireService()) return;
            String text = readClipboard();
            if (text == null || text.isEmpty()) {
                toast("手机剪贴板没有文本");
                return;
            }
            service.sendClipboard(text, true);
        });
        LinearLayout.LayoutParams p3 = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        p3.topMargin = dp(9);
        card.addView(paste, p3);
        return withMargins(card);
    }

    private View buildShortcutCard() {
        LinearLayout card = card();
        card.setPadding(dp(18), dp(16), dp(18), dp(16));

        LinearLayout header = new LinearLayout(this);
        header.setGravity(Gravity.CENTER_VERTICAL);
        card.addView(header);

        TextView title = cardTitle("快捷键");
        LinearLayout.LayoutParams titleParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f);
        header.addView(title, titleParams);

        TextView add = new TextView(this);
        add.setText("＋ 添加");
        add.setTextColor(C_ACCENT);
        add.setTextSize(13);
        add.setTypeface(Typeface.DEFAULT_BOLD);
        add.setPadding(dp(10), dp(6), 0, dp(6));
        add.setOnClickListener(v -> showShortcutDialog(null));
        header.addView(add);

        TextView tip = new TextView(this);
        tip.setText("点一下执行，长按编辑或删除。带“电脑”的动作需要保持连接。");
        tip.setTextColor(C_MUTED);
        tip.setTextSize(12);
        tip.setPadding(0, dp(5), 0, dp(8));
        card.addView(tip);

        shortcutEmpty = new TextView(this);
        shortcutEmpty.setText("还没有快捷键，点右上角添加。");
        shortcutEmpty.setTextColor(C_MUTED);
        shortcutEmpty.setTextSize(13);
        shortcutEmpty.setPadding(0, dp(12), 0, dp(12));
        shortcutEmpty.setVisibility(View.GONE);
        card.addView(shortcutEmpty);

        shortcutGrid = new GridLayout(this);
        shortcutGrid.setColumnCount(2);
        shortcutGrid.setAlignmentMode(GridLayout.ALIGN_BOUNDS);
        card.addView(shortcutGrid, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        return withMargins(card);
    }

    private View buildFileCard() {
        LinearLayout card = card();
        card.setPadding(dp(18), dp(16), dp(18), dp(14));
        card.addView(cardTitle("WiFi 文件互传"));

        TextView tip = new TextView(this);
        tip.setText("手机 → 电脑：选择文件发送。电脑 → 手机：在 Windows 端发送，自动保存到“下载/KeyDeck”。");
        tip.setTextColor(C_MUTED);
        tip.setTextSize(12);
        tip.setPadding(0, dp(6), 0, dp(10));
        card.addView(tip);

        TextView choose = actionButton("选择文件发送到电脑", false);
        choose.setOnClickListener(v -> {
            if (!requireService()) return;
            Intent intent = new Intent(Intent.ACTION_OPEN_DOCUMENT);
            intent.addCategory(Intent.CATEGORY_OPENABLE);
            intent.setType("*/*");
            intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION);
            startActivityForResult(intent, REQUEST_FILE);
        });
        card.addView(choose, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        fileProgress = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        fileProgress.setMax(100);
        fileProgress.setProgress(0);
        LinearLayout.LayoutParams progressParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(8));
        progressParams.topMargin = dp(12);
        card.addView(fileProgress, progressParams);

        fileText = new TextView(this);
        fileText.setText("等待文件传输");
        fileText.setTextColor(C_MUTED);
        fileText.setTextSize(12);
        fileText.setPadding(0, dp(8), 0, dp(10));
        card.addView(fileText);

        TextView textTitle = new TextView(this);
        textTitle.setText("文本传输（手动）");
        textTitle.setTextColor(C_TEXT);
        textTitle.setTextSize(14);
        textTitle.setTypeface(Typeface.DEFAULT_BOLD);
        textTitle.setPadding(0, dp(14), 0, dp(4));
        card.addView(textTitle);

        textTransferInput = new EditText(this);
        textTransferInput.setHint("输入要发送到电脑的文本");
        styleField(textTransferInput);
        textTransferInput.setSingleLine(false);
        textTransferInput.setInputType(InputType.TYPE_CLASS_TEXT
                | InputType.TYPE_TEXT_FLAG_MULTI_LINE
                | InputType.TYPE_TEXT_FLAG_CAP_SENTENCES);
        textTransferInput.setMinLines(3);
        textTransferInput.setMaxLines(6);
        textTransferInput.setVerticalScrollBarEnabled(true);
        textTransferInput.setHorizontalScrollBarEnabled(false);
        textTransferInput.setMovementMethod(new ScrollingMovementMethod());
        textTransferInput.setOnFocusChangeListener((v, hasFocus) -> {
            if (hasFocus && mainScroll != null) focusScrollY = mainScroll.getScrollY();
        });
        // Do not auto-scroll on focus: returning from another app would otherwise
        // jump the page back to the text box.  adjustResize keeps it visible while
        // the keyboard is open.
        // The page itself is scrollable; while the user drags inside the text
        // box, keep the gesture for the EditText so a long / multi-line text
        // can actually be scrolled instead of scrolling the whole page.
        textTransferInput.setOnTouchListener((v, event) -> {
            if (event.getAction() == MotionEvent.ACTION_DOWN) {
                v.getParent().requestDisallowInterceptTouchEvent(true);
            } else if (event.getAction() == MotionEvent.ACTION_UP
                    || event.getAction() == MotionEvent.ACTION_CANCEL) {
                v.getParent().requestDisallowInterceptTouchEvent(false);
            }
            return false;
        });
        card.addView(textTransferInput);

        LinearLayout textRow = new LinearLayout(this);
        textRow.setOrientation(LinearLayout.HORIZONTAL);
        textRow.setPadding(0, dp(4), 0, dp(8));
        card.addView(textRow);

        TextView sendText = actionButton("发送文本到电脑", true);
        sendText.setOnClickListener(v -> {
            if (!requireService()) return;
            String value = textTransferInput.getText().toString();
            if (value.isEmpty()) {
                toast("请先输入文本");
                return;
            }
            service.sendAction("set_text", value);
            toast("已发送文本到电脑剪贴板");
        });
        sendText.setTextSize(12f);
        sendText.setPadding(dp(5), dp(12), dp(5), dp(12));
        textRow.addView(sendText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

        TextView readText = actionButton("读取电脑文本", false);
        readText.setOnClickListener(v -> {
            if (!requireService()) return;
            service.requestClipboard();
            toast("正在读取电脑文本…");
        });
        LinearLayout.LayoutParams readParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f);
        readParams.setMargins(dp(8), 0, 0, 0);
        readText.setTextSize(12f);
        readText.setPadding(dp(5), dp(12), dp(5), dp(12));
        textRow.addView(readText, readParams);

        TextView clearText = actionButton("清空", false);
        clearText.setOnClickListener(v -> {
            textTransferInput.setText("");
            toast("已清空输入框");
        });
        LinearLayout.LayoutParams clearParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 0.62f);
        clearParams.setMargins(dp(8), 0, 0, 0);
        textRow.addView(clearText, clearParams);

        TextView downloads = new TextView(this);
        downloads.setText("打开手机下载目录");
        downloads.setTextColor(C_ACCENT);
        downloads.setTextSize(13);
        downloads.setPadding(0, dp(4), 0, 0);
        downloads.setOnClickListener(v -> {
            try {
                startActivity(new Intent(DownloadManager.ACTION_VIEW_DOWNLOADS));
            } catch (Exception e) {
                toast("无法打开下载目录");
            }
        });
        card.addView(downloads);
        return withMargins(card);
    }

    private View buildFooterCard() {
        LinearLayout card = card();
        card.setPadding(dp(18), dp(14), dp(18), dp(14));
        TextView text = new TextView(this);
        text.setText("前台服务保持连接 · 断网自动重连\n主通道：局域网 WiFi TCP   备用：BLE（仅小消息，不传文件）");
        text.setTextColor(C_MUTED);
        text.setTextSize(12);
        text.setLineSpacing(dp(3), 1f);
        card.addView(text);
        return withMargins(card);
    }

    private void updateLastLabel() {
        if (lastLabel == null) return;
        String host = Prefs.lastHost(this);
        String name = Prefs.lastServerName(this);
        if (host == null || host.isEmpty()) {
            lastLabel.setText("还没有连接记录");
        } else {
            lastLabel.setText("上次连接：" + (name == null || name.isEmpty() ? host : name) + "  ·  " + host + ":" + Prefs.lastPort(this));
        }
    }

    private void rebuildShortcuts() {
        if (shortcutGrid == null) return;
        shortcutGrid.removeAllViews();
        shortcutEmpty.setVisibility(shortcuts.isEmpty() ? View.VISIBLE : View.GONE);
        for (Shortcut shortcut : shortcuts) {
            LinearLayout tile = new LinearLayout(this);
            tile.setOrientation(LinearLayout.VERTICAL);
            tile.setPadding(dp(12), dp(10), dp(12), dp(10));
            tile.setBackground(rounded(0xFFFFFFFF, dp(12), C_LINE, 1));
            GridLayout.LayoutParams params = new GridLayout.LayoutParams();
            params.width = 0;
            params.height = dp(88);
            params.columnSpec = GridLayout.spec(GridLayout.UNDEFINED, 1f);
            params.setMargins(dp(4), dp(4), dp(4), dp(4));
            tile.setLayoutParams(params);

            TextView icon = new TextView(this);
            icon.setText(iconFor(shortcut.type));
            icon.setTextSize(18);
            icon.setTextColor(C_ACCENT);
            tile.addView(icon);

            TextView label = new TextView(this);
            label.setText(shortcut.label);
            label.setTextColor(C_TEXT);
            label.setTextSize(13);
            label.setTypeface(Typeface.DEFAULT_BOLD);
            label.setMaxLines(2);
            label.setPadding(0, dp(3), 0, 0);
            tile.addView(label);

            TextView type = new TextView(this);
            type.setText(Shortcut.typeLabel(shortcut.type));
            type.setTextColor(C_MUTED);
            type.setTextSize(10);
            type.setMaxLines(1);
            type.setPadding(0, dp(2), 0, 0);
            tile.addView(type);

            tile.setOnClickListener(v -> executeShortcut(shortcut));
            tile.setOnLongClickListener(v -> {
                showShortcutDialog(shortcut);
                return true;
            });
            shortcutGrid.addView(tile);
        }
    }

    private String iconFor(String type) {
        switch (type) {
            case Shortcut.GET_CLIPBOARD: return "⇣";
            case Shortcut.SEND_CLIPBOARD: return "⇡";
            case Shortcut.PASTE_TO_PC: return "⌘";
            case Shortcut.OPEN_URL_PC:
            case Shortcut.OPEN_URL_PHONE: return "↗";
            case Shortcut.OPEN_APP_PC:
            case Shortcut.OPEN_APP_LABEL:
            case Shortcut.OPEN_APP_PHONE: return "▣";
            case Shortcut.PC_HOTKEY: return "⌨";
            case Shortcut.PC_SYSTEM:
            case Shortcut.PC_WINDOW: return "⚙";
            default: return "◆";
        }
    }

    private void executeShortcut(Shortcut shortcut) {
        if (!requireService()) return;
        switch (shortcut.type) {
            case Shortcut.GET_CLIPBOARD:
                service.requestClipboard();
                break;
            case Shortcut.SEND_CLIPBOARD: {
                String text = readClipboard();
                if (text.isEmpty()) {
                    toast("手机剪贴板没有文本");
                    return;
                }
                service.sendClipboard(text, false);
                break;
            }
            case Shortcut.PASTE_TO_PC: {
                String text = readClipboard();
                if (text.isEmpty()) {
                    toast("手机剪贴板没有文本");
                    return;
                }
                service.sendClipboard(text, true);
                break;
            }
            case Shortcut.OPEN_URL_PC:
                if (!service.isConnected()) {
                    toast("请先连接电脑");
                    return;
                }
                service.sendAction("open_url", shortcut.arg);
                toast("已让电脑打开网址");
                break;
            case Shortcut.OPEN_APP_PC:
                if (!service.isConnected()) {
                    toast("请先连接电脑");
                    return;
                }
                service.sendAction("open_app", shortcut.arg);
                toast("已让电脑打开应用");
                break;
            case Shortcut.OPEN_APP_LABEL:
                if (!service.isConnected()) {
                    toast("请先连接电脑");
                    return;
                }
                service.sendAction("open_app_label", shortcut.arg);
                toast("已让电脑打开应用");
                break;
            case Shortcut.PC_HOTKEY:
                if (!service.isConnected()) {
                    toast("请先连接电脑");
                    return;
                }
                service.sendAction("hotkey", shortcut.arg);
                toast("已发送按键");
                break;
            case Shortcut.PC_SYSTEM:
                if (!service.isConnected()) {
                    toast("请先连接电脑");
                    return;
                }
                service.sendAction("system", shortcut.arg);
                toast("已发送系统命令");
                break;
            case Shortcut.PC_WINDOW:
                if (!service.isConnected()) {
                    toast("请先连接电脑");
                    return;
                }
                service.sendAction("window", shortcut.arg);
                toast("已发送窗口命令");
                break;
            case Shortcut.ENABLE_HOTKEY:
            case Shortcut.DISABLE_HOTKEY:
            case Shortcut.TOGGLE_HOTKEY:
                if (!service.isConnected()) {
                    toast("请先连接电脑");
                    return;
                }
                String target = shortcut.arg == null ? "" : shortcut.arg.trim();
                if (target.isEmpty() || "all".equalsIgnoreCase(target) || "全部".equals(target)) target = "__all__";
                if (Shortcut.ENABLE_HOTKEY.equals(shortcut.type)) service.sendAction("enable_hotkey", target);
                else if (Shortcut.DISABLE_HOTKEY.equals(shortcut.type)) service.sendAction("disable_hotkey", target);
                else service.sendAction("toggle_hotkey", target);
                toast("已发送快捷键开关");
                break;
            case Shortcut.PC_NOTIFY:
                if (!service.isConnected()) {
                    toast("请先连接电脑");
                    return;
                }
                service.sendAction("notify", shortcut.arg);
                toast("已发送电脑通知");
                break;
            case Shortcut.OPEN_URL_PHONE:
                try {
                    Intent url = new Intent(Intent.ACTION_VIEW, Uri.parse(shortcut.arg));
                    startActivity(url);
                } catch (Exception e) {
                    toast("无法打开网址");
                }
                break;
            case Shortcut.OPEN_APP_PHONE:
                try {
                    Intent app = getPackageManager().getLaunchIntentForPackage(shortcut.arg);
                    if (app == null) {
                        toast("未安装该应用，或包名不正确");
                        return;
                    }
                    startActivity(app);
                } catch (Exception e) {
                    toast("无法打开应用");
                }
                break;
            case Shortcut.PASTE_TEXT_PC:
                if (!service.isConnected()) {
                    toast("请先连接电脑");
                    return;
                }
                service.sendClipboard(shortcut.arg, true);
                break;
        }
    }

    private void showConnectDialog() {
        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);

        body.addView(sheetLabel("发现的电脑"));
        final LinearLayout discoveredBox = new LinearLayout(this);
        discoveredBox.setOrientation(LinearLayout.VERTICAL);
        body.addView(discoveredBox);

        final TextView discoverInfo = new TextView(this);
        discoverInfo.setText("正在搜索同一 Wi-Fi 下的电脑…");
        discoverInfo.setTextColor(C_MUTED);
        discoverInfo.setTextSize(12);
        discoverInfo.setPadding(0, dp(4), 0, dp(6));
        body.addView(discoverInfo);

        TextView rescan = new TextView(this);
        rescan.setText("重新搜索");
        rescan.setTextColor(C_ACCENT);
        rescan.setTextSize(13);
        rescan.setTypeface(Typeface.DEFAULT_BOLD);
        rescan.setPadding(dp(12), dp(8), dp(12), dp(8));
        rescan.setBackground(rounded(C_ACCENT_SOFT, dp(10), 0xFFDBEAFE, 1));
        LinearLayout.LayoutParams rescanParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        rescanParams.topMargin = dp(2);
        body.addView(rescan, rescanParams);

        body.addView(sheetLabel("手动输入"));
        final EditText hostInput = new EditText(this);
        hostInput.setHint("电脑 IP，例如 192.168.1.20");
        hostInput.setInputType(InputType.TYPE_CLASS_TEXT);
        hostInput.setText(Prefs.lastHost(this));
        styleField(hostInput);
        body.addView(hostInput);

        final EditText portInput = new EditText(this);
        portInput.setHint("端口");
        portInput.setInputType(InputType.TYPE_CLASS_NUMBER);
        portInput.setText(String.valueOf(Prefs.lastPort(this)));
        styleField(portInput);
        body.addView(portInput);

        TextView help = new TextView(this);
        help.setText("电脑端打开 KeyDeck，允许防火墙访问，并确保手机与电脑在同一 Wi-Fi。首次连接会单独弹出一次配对码。");
        help.setTextColor(C_MUTED);
        help.setTextSize(12);
        help.setPadding(0, dp(4), 0, dp(8));
        body.addView(help);

        final Dialog[] holder = new Dialog[1];
        Runnable search = () -> {
            if (discovery != null) discovery.stop();
            discoveredBox.removeAllViews();
            discoverInfo.setText("正在搜索同一 Wi-Fi 下的电脑…");
            discovery = new DiscoveryClient(this);
            discovery.start(new DiscoveryClient.Callback() {
                @Override
                public void onFound(String name, String host, int port, boolean pairing) {
                    runOnUiThread(() -> {
                        TextView device = new TextView(MainActivity.this);
                        device.setText(name + "\n" + host + ":" + port + (pairing ? "  · 需配对" : ""));
                        device.setTextColor(C_TEXT);
                        device.setTextSize(14);
                        device.setTypeface(Typeface.DEFAULT_BOLD);
                        device.setPadding(dp(14), dp(12), dp(14), dp(12));
                        device.setBackground(rounded(C_CARD, dp(12), C_LINE, 1));
                        LinearLayout.LayoutParams deviceParams = new LinearLayout.LayoutParams(
                                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
                        deviceParams.topMargin = dp(6);
                        device.setLayoutParams(deviceParams);
                        device.setOnClickListener(v -> {
                            hostInput.setText(host);
                            portInput.setText(String.valueOf(port));
                        });
                        discoveredBox.addView(device);
                        discoverInfo.setText("发现 " + discoveredBox.getChildCount() + " 台电脑，点一下填入地址");
                    });
                }

                @Override
                public void onFinished() {
                    runOnUiThread(() -> {
                        if (discoveredBox.getChildCount() == 0)
                            discoverInfo.setText("没有发现电脑。请检查 Wi-Fi，或手动输入电脑 IP。");
                    });
                }
            });
        };
        rescan.setOnClickListener(v -> search.run());

        Runnable connectAction = () -> {
            String host = hostInput.getText().toString().trim();
            if (host.isEmpty()) {
                toast("请输入电脑 IP 地址");
                return;
            }
            int parsedPort;
            try {
                parsedPort = Integer.parseInt(portInput.getText().toString().trim());
            } catch (Exception e) {
                parsedPort = Protocol.PORT;
            }
            if (service == null) {
                toast("服务尚未就绪，请稍后重试");
                return;
            }
            final String targetHost = host;
            final int targetPort = parsedPort;
            Runnable doConnect = () -> {
                if (holder[0] != null) holder[0].dismiss();
                // Pairing is asked exactly once, by the pairing sheet, if needed.
                service.connect(targetHost, targetPort, "");
            };
            if (!hasWifiTransport()) {
                showMobileDataWarning(doConnect);
            } else {
                doConnect.run();
            }
        };

        holder[0] = buildSheet("连接电脑", "自动发现或手动输入电脑地址", body, 88, "连接", connectAction, null);
        holder[0].setOnDismissListener(d -> {
            if (discovery != null) {
                discovery.stop();
                discovery = null;
            }
        });
        search.run();
    }

    private void showPairingDialog(final String host, final int port, String message) {
        // A retry can report pairing_required again while the previous sheet is
        // still open. Keep exactly one pairing UI on screen.
        if (pairingAwaitingResult) return;
        if (pairingSheet != null && pairingSheet.isShowing()) {
            // A reconnect can report pairing_required again while the user is
            // still typing. Keep the same sheet; otherwise a second box appears.
            return;
        }
        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);
        TextView info = new TextView(this);
        info.setText(message == null || message.isEmpty() ? "请输入电脑 KeyDeck 上显示的 6 位配对码。" : message);
        info.setTextColor(C_MUTED);
        info.setTextSize(13);
        info.setPadding(0, dp(4), 0, dp(12));
        body.addView(info);
        final EditText input = new EditText(this);
        input.setHint("6 位配对码");
        input.setInputType(InputType.TYPE_CLASS_NUMBER);
        styleField(input);
        body.addView(input);
        final Dialog[] holder = new Dialog[1];
        Runnable connect = () -> {
            String code = input.getText().toString().trim();
            if (code.isEmpty()) {
                toast("配对码不能为空");
                return;
            }
            if (holder[0] != null) holder[0].dismiss();
            pairingAwaitingResult = true;
            if (service != null) service.connect(host, port, code);
        };
        holder[0] = buildSheet("需要配对", "首次连接需要输入电脑上的配对码", body, 52, "连接", connect, null);
        pairingSheet = holder[0];
        holder[0].setOnDismissListener(d -> {
            if (pairingSheet == d) pairingSheet = null;
        });
        input.requestFocus();
    }

    private void registerNetworkWatcher() {
        try {
            ConnectivityManager cm = (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
            networkCallback = new ConnectivityManager.NetworkCallback() {
                @Override public void onAvailable(Network network) {
                    runOnUiThread(MainActivity.this::refreshNetworkBanner);
                }
                @Override public void onLost(Network network) {
                    runOnUiThread(MainActivity.this::refreshNetworkBanner);
                }
                @Override public void onCapabilitiesChanged(Network network, NetworkCapabilities caps) {
                    runOnUiThread(MainActivity.this::refreshNetworkBanner);
                }
            };
            cm.registerDefaultNetworkCallback(networkCallback);
        } catch (Exception ignored) {
        }
    }

    private void ensureTextInputVisible() {
        if (textTransferInput == null || !textTransferInput.hasFocus() || mainScroll == null) return;
        Rect frame = new Rect();
        mainScroll.getWindowVisibleDisplayFrame(frame);
        int[] location = new int[2];
        textTransferInput.getLocationOnScreen(location);
        int inputBottom = location[1] + textTransferInput.getHeight();
        int limit = frame.bottom - dp(16);
        if (inputBottom > limit) {
            mainScroll.smoothScrollBy(0, inputBottom - limit);
        }
    }

    private boolean isMobileDataOnly() {
        try {
            ConnectivityManager cm = (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
            Network active = cm.getActiveNetwork();
            NetworkCapabilities activeCaps = active == null ? null : cm.getNetworkCapabilities(active);
            if (activeCaps != null) {
                if (activeCaps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                        || activeCaps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) return false;
                if (activeCaps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) return true;
            }
            // Some ROMs hide the transport from the active network.  Fall back to
            // the legacy active-network type and then to the full network list.
            android.net.NetworkInfo legacy = cm.getActiveNetworkInfo();
            if (legacy != null && legacy.isConnected()
                    && legacy.getType() == ConnectivityManager.TYPE_MOBILE) return true;
            boolean wifi = false;
            boolean cellular = false;
            for (Network network : cm.getAllNetworks()) {
                NetworkCapabilities caps = cm.getNetworkCapabilities(network);
                if (caps == null) continue;
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                        || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) wifi = true;
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) cellular = true;
            }
            return cellular && !wifi;
        } catch (Exception e) {
            return false;
        }
    }

    private boolean hasWifiTransport() {
        try {
            ConnectivityManager cm = (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
            for (Network network : cm.getAllNetworks()) {
                NetworkCapabilities caps = cm.getNetworkCapabilities(network);
                if (caps != null && (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                        || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))) return true;
            }
        } catch (Exception ignored) {
        }
        return false;
    }

    private void refreshNetworkBanner() {
        if (networkBanner == null) return;
        boolean wifi = hasWifiTransport();
        boolean mobile = isMobileDataOnly();
        if (wifi) {
            networkBanner.setVisibility(View.GONE);
            if (networkWarningDialog != null && networkWarningDialog.isShowing()) {
                networkWarningDialog.dismiss();
            }
        } else if (mobile) {
            networkBanner.setText("当前使用移动数据 · 请连接与电脑相同的 Wi-Fi");
            networkBanner.setVisibility(View.VISIBLE);
        } else {
            networkBanner.setText("未检测到 Wi-Fi · 请连接与电脑相同的 Wi-Fi");
            networkBanner.setVisibility(View.VISIBLE);
        }
    }

    private void showMobileDataWarning(final Runnable connectAction) {
        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);
        TextView text = new TextView(this);
        text.setText("手机当前没有连接 Wi-Fi" + (isMobileDataOnly() ? "，正在使用移动流量" : "") + "。\n\n"
                + "电脑和手机需要连接同一个 Wi-Fi 才能直连；继续大概率会连接失败。");
        text.setTextColor(C_MUTED);
        text.setTextSize(13);
        text.setPadding(0, dp(6), 0, dp(10));
        body.addView(text);
        final Dialog[] holder = new Dialog[1];
        holder[0] = buildSheet("网络提醒", null, body, 0, "仍然连接", () -> {
            if (holder[0] != null) holder[0].dismiss();
            connectAction.run();
        }, null);
        networkWarningDialog = holder[0];
        holder[0].setOnDismissListener(d -> {
            if (networkWarningDialog == d) networkWarningDialog = null;
        });
    }

    private void showConfirmSheet(String title, String message, String primaryText, final Runnable action) {        LinearLayout body = new LinearLayout(this);
        TextView text = new TextView(this);
        text.setText(message);
        text.setTextColor(C_MUTED);
        text.setTextSize(13);
        text.setPadding(0, dp(6), 0, dp(10));
        body.addView(text);
        final Dialog[] holder = new Dialog[1];
        holder[0] = buildSheet(title, null, body, 0, primaryText, () -> {
            if (holder[0] != null) holder[0].dismiss();
            action.run();
        }, null);
    }

    private void showInfoSheet(String title, String text) {
        LinearLayout body = new LinearLayout(this);
        TextView content = new TextView(this);
        content.setText(text);
        content.setTextColor(C_TEXT);
        content.setTextSize(13);
        content.setLineSpacing(dp(3), 1f);
        content.setPadding(0, dp(4), 0, dp(8));
        body.addView(content);
        final Dialog[] holder = new Dialog[1];
        holder[0] = buildSheet(title, null, body, 78, "知道了", () -> {
            if (holder[0] != null) holder[0].dismiss();
        }, null);
    }

    private String nextShortcutLabel() {
        int n = 1;
        while (true) {
            String candidate = "快捷键" + n;
            boolean used = false;
            for (Shortcut shortcut : shortcuts) {
                if (candidate.equals(shortcut.label)) {
                    used = true;
                    break;
                }
            }
            if (!used) return candidate;
            n++;
        }
    }

    private void showShortcutDialog(final Shortcut existing) {
        final Shortcut target = existing == null ? new Shortcut() : existing;
        if (existing == null) target.label = nextShortcutLabel();
        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);
        body.setPadding(0, 0, 0, dp(4));

        body.addView(sheetLabel("按钮名称"));
        final EditText label = new EditText(this);
        label.setHint("例如：复制、打开主页、锁屏");
        label.setText(target.label);
        label.setInputType(InputType.TYPE_CLASS_TEXT);
        styleField(label);
        body.addView(label);

        final String[] typeKeys = Shortcut.TYPE_KEYS;
        final String[] typeLabels = Shortcut.TYPE_LABELS;
        final int[] typeIndex = {0};
        for (int i = 0; i < typeKeys.length; i++) {
            if (typeKeys[i].equals(target.type)) typeIndex[0] = i;
        }
        final ChoiceState[] typeChoice = new ChoiceState[1];
        typeChoice[0] = choiceBlock(body, "动作类型", typeLabels[typeIndex[0]], null);

        final EditText arg = new EditText(this);
        arg.setText(target.arg);
        arg.setInputType(InputType.TYPE_CLASS_TEXT);
        arg.setHint(Shortcut.hintFor(target.type));
        styleField(arg);

        final TextView argLabel = sheetLabel("参数 / 指令");
        final LinearLayout argBlock = new LinearLayout(this);
        argBlock.setOrientation(LinearLayout.VERTICAL);
        argBlock.addView(arg);
        body.addView(argLabel);
        body.addView(argBlock);

        final List<String> appIds = new ArrayList<>();
        final List<String> appLabels = new ArrayList<>();
        try {
            JSONArray array = new JSONArray(Prefs.appsJson(this));
            for (int i = 0; i < array.length(); i++) {
                JSONObject obj = array.optJSONObject(i);
                if (obj == null) continue;
                appIds.add(obj.optString("id"));
                appLabels.add(obj.optString("label", "应用"));
            }
        } catch (Exception ignored) {
        }
        if (appLabels.isEmpty()) {
            appIds.add("");
            appLabels.add("（电脑端还没有添加应用标签）");
        }
        final ChoiceState[] appChoice = new ChoiceState[1];
        appChoice[0] = choiceBlock(body, "电脑应用标签", appLabels.get(0), null);
        appChoice[0].labels = appLabels.toArray(new String[0]);
        appChoice[0].values = appIds.toArray(new String[0]);
        appChoice[0].index = Math.max(0, appIds.indexOf(target.arg));
        appChoice[0].value.setText(appLabels.get(appChoice[0].index));

        final String[] systemLabels = {
                "锁定电脑", "睡眠", "显示桌面", "静音", "音量 +", "音量 -",
                "关闭当前窗口", "任务管理器", "其他（自定义英文指令）"
        };
        final String[] systemValues = {
                "lock", "sleep", "show_desktop", "mute", "volume_up", "volume_down",
                "close_window", "task_manager", "__custom__"
        };
        final String[] windowLabels = {
                "左半屏", "右半屏", "最大化", "最小化", "居中", "移到下一个显示器", "其他（自定义英文指令）"
        };
        final String[] windowValues = {
                "left", "right", "maximize", "minimize", "center", "next_monitor", "__custom__"
        };
        final ChoiceState[] commandChoice = new ChoiceState[1];
        commandChoice[0] = choiceBlock(body, "电脑命令", systemLabels[0], null);
        commandChoice[0].labels = systemLabels;
        commandChoice[0].values = systemValues;
        commandChoice[0].index = 0;

        final String[] hotkeyLabels = {
                "复制 Ctrl+C", "粘贴 Ctrl+V", "剪切 Ctrl+X", "撤销 Ctrl+Z", "全选 Ctrl+A", "保存 Ctrl+S",
                "关闭当前窗口 Alt+F4", "切换窗口 Alt+Tab", "显示桌面 Win+D", "打开资源管理器 Win+E",
                "运行 Win+R", "锁屏 Win+L", "任务管理器 Ctrl+Shift+Esc", "其他（自定义英文）"
        };
        final String[] hotkeyValues = {
                "ctrl+c", "ctrl+v", "ctrl+x", "ctrl+z", "ctrl+a", "ctrl+s",
                "alt+f4", "alt+tab", "win+d", "win+e", "win+r", "win+l", "ctrl+shift+esc", "__custom__"
        };
        final ChoiceState[] hotkeyChoice = new ChoiceState[1];
        hotkeyChoice[0] = choiceBlock(body, "电脑按键", hotkeyLabels[0], null);
        hotkeyChoice[0].labels = hotkeyLabels;
        hotkeyChoice[0].values = hotkeyValues;
        hotkeyChoice[0].index = 0;

        final TextView hint = new TextView(this);
        hint.setText(Shortcut.hintFor(target.type));
        hint.setTextColor(C_MUTED);
        hint.setTextSize(12);
        hint.setPadding(0, dp(8), 0, dp(8));
        body.addView(hint);

        final Runnable refresh = () -> {
            String key = typeKeys[typeIndex[0]];
            typeChoice[0].value.setText(typeLabels[typeIndex[0]]);
            boolean noArg = Shortcut.noArg(key);
            boolean appLabel = Shortcut.OPEN_APP_LABEL.equals(key);
            boolean system = Shortcut.PC_SYSTEM.equals(key);
            boolean window = Shortcut.PC_WINDOW.equals(key);
            boolean command = system || window;
            boolean hotkey = Shortcut.PC_HOTKEY.equals(key);
            if (command) {
                commandChoice[0].labels = system ? systemLabels : windowLabels;
                commandChoice[0].values = system ? systemValues : windowValues;
                commandChoice[0].value.setText(commandChoice[0].labels[
                        Math.max(0, Math.min(commandChoice[0].index, commandChoice[0].labels.length - 1))]);
            }
            if (hotkey) {
                hotkeyChoice[0].value.setText(hotkeyLabels[
                        Math.max(0, Math.min(hotkeyChoice[0].index, hotkeyLabels.length - 1))]);
            }
            if (appLabel) {
                appChoice[0].value.setText(appLabels.get(
                        Math.max(0, Math.min(appChoice[0].index, appLabels.size() - 1))));
            }
            boolean customCommand = command && "__custom__".equals(
                    commandChoice[0].values[Math.max(0, Math.min(commandChoice[0].index,
                            commandChoice[0].values.length - 1))]);
            boolean customHotkey = hotkey && "__custom__".equals(
                    hotkeyValues[Math.max(0, Math.min(hotkeyChoice[0].index, hotkeyValues.length - 1))]);
            argLabel.setVisibility(!noArg && !appLabel && (!command || customCommand)
                    && (!hotkey || customHotkey) ? View.VISIBLE : View.GONE);
            argBlock.setVisibility(argLabel.getVisibility());
            arg.setHint(Shortcut.hintFor(key));
            appChoice[0].label.setVisibility(appLabel ? View.VISIBLE : View.GONE);
            appChoice[0].block.setVisibility(appLabel ? View.VISIBLE : View.GONE);
            commandChoice[0].label.setVisibility(command ? View.VISIBLE : View.GONE);
            commandChoice[0].block.setVisibility(command ? View.VISIBLE : View.GONE);
            hotkeyChoice[0].label.setVisibility(hotkey ? View.VISIBLE : View.GONE);
            hotkeyChoice[0].block.setVisibility(hotkey ? View.VISIBLE : View.GONE);
            hint.setText(Shortcut.hintFor(key));
            hint.setVisibility(noArg && !appLabel ? View.GONE : View.VISIBLE);
        };

        typeChoice[0].row.setOnClickListener(v -> showChoiceSheet("动作类型", typeLabels, typeIndex[0], idx -> {
            typeIndex[0] = idx;
            String key = typeKeys[idx];
            arg.setText("");
            target.arg = "";
            commandChoice[0].index = 0;
            hotkeyChoice[0].index = 0;
            if (Shortcut.PC_SYSTEM.equals(key) || Shortcut.PC_WINDOW.equals(key)) {
                commandChoice[0].index = 0;
            }
            refresh.run();
        }));
        appChoice[0].row.setOnClickListener(v -> showChoiceSheet("电脑应用标签", appChoice[0].labels,
                appChoice[0].index, idx -> {
                    appChoice[0].index = idx;
                    refresh.run();
                }));
        commandChoice[0].row.setOnClickListener(v -> showChoiceSheet("电脑命令", commandChoice[0].labels,
                commandChoice[0].index, idx -> {
                    commandChoice[0].index = idx;
                    refresh.run();
                }));
        hotkeyChoice[0].row.setOnClickListener(v -> showChoiceSheet("电脑按键", hotkeyLabels,
                hotkeyChoice[0].index, idx -> {
                    hotkeyChoice[0].index = idx;
                    refresh.run();
                }));

        // 初始化已有值的下拉状态。
        String initialKey = typeKeys[typeIndex[0]];
        if (Shortcut.PC_SYSTEM.equals(initialKey) || Shortcut.PC_WINDOW.equals(initialKey)) {
            boolean system = Shortcut.PC_SYSTEM.equals(initialKey);
            commandChoice[0].labels = system ? systemLabels : windowLabels;
            commandChoice[0].values = system ? systemValues : windowValues;
            int index = commandChoice[0].values.length - 1;
            for (int i = 0; i < commandChoice[0].values.length; i++) {
                if (commandChoice[0].values[i].equals(target.arg)) { index = i; break; }
            }
            commandChoice[0].index = index;
        }
        if (Shortcut.PC_HOTKEY.equals(initialKey)) {
            int index = hotkeyValues.length - 1;
            for (int i = 0; i < hotkeyValues.length; i++) {
                if (hotkeyValues[i].equals(target.arg)) { index = i; break; }
            }
            hotkeyChoice[0].index = index;
        }
        refresh.run();

        final Dialog[] dialogHolder = new Dialog[1];
        Runnable saveAction = () -> {
            String name = label.getText().toString().trim();
            if (name.isEmpty()) {
                toast("请输入按钮名称");
                return;
            }
            String key = typeKeys[typeIndex[0]];
            String argument;
            if (Shortcut.OPEN_APP_LABEL.equals(key)) {
                if (appChoice[0].index < 0 || appIds.get(appChoice[0].index).isEmpty()) {
                    toast("请先在电脑端添加应用标签，并保持连接刷新");
                    return;
                }
                argument = appIds.get(appChoice[0].index);
            } else if (Shortcut.PC_HOTKEY.equals(key)) {
                argument = hotkeyValues[hotkeyChoice[0].index];
                if ("__custom__".equals(argument)) {
                    argument = arg.getText().toString().trim();
                    if (argument.isEmpty()) {
                        toast("请输入自定义按键组合");
                        return;
                    }
                }
            } else if (Shortcut.PC_SYSTEM.equals(key) || Shortcut.PC_WINDOW.equals(key)) {
                argument = commandChoice[0].values[commandChoice[0].index];
                if ("__custom__".equals(argument)) {
                    argument = arg.getText().toString().trim();
                    if (argument.isEmpty()) {
                        toast("请输入自定义英文指令");
                        return;
                    }
                }
            } else if (Shortcut.noArg(key)) {
                argument = "";
            } else if (Shortcut.hotkeyTarget(key)) {
                argument = arg.getText().toString().trim();
                if (argument.isEmpty()) argument = "__all__";
                else if ("all".equalsIgnoreCase(argument) || "全部".equals(argument)) argument = "__all__";
            } else {
                argument = arg.getText().toString().trim();
                if (argument.isEmpty()) {
                    toast("请填写参数");
                    return;
                }
            }
            target.label = name;
            target.type = key;
            target.arg = argument;
            boolean exists = false;
            for (Shortcut shortcut : shortcuts) {
                if (shortcut.id.equals(target.id)) {
                    exists = true;
                    break;
                }
            }
            if (!exists) shortcuts.add(target);
            ShortcutStore.save(this, shortcuts);
            rebuildShortcuts();
            if (dialogHolder[0] != null) dialogHolder[0].dismiss();
        };

        Runnable deleteAction = existing == null ? null : () -> {
            shortcuts.remove(target);
            ShortcutStore.save(this, shortcuts);
            rebuildShortcuts();
            toast("已删除");
        };

        dialogHolder[0] = buildSheet(
                existing == null ? "添加快捷键" : "编辑快捷键",
                "手机 App 上显示的一键动作",
                body, 67, "保存", saveAction, deleteAction);
    }

    private void showSettings() {
        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);

        boolean connected = service != null && LinkService.STATE_CONNECTED.equals(service.state());
        LinearLayout statusBox = new LinearLayout(this);
        statusBox.setOrientation(LinearLayout.VERTICAL);
        statusBox.setPadding(dp(16), dp(13), dp(16), dp(13));
        statusBox.setBackground(rounded(C_ACCENT_SOFT, dp(14), 0xFFDBEAFE, 1));
        TextView stateTitle = new TextView(this);
        stateTitle.setText(connected ? "已连接电脑" : "当前未连接");
        stateTitle.setTextColor(connected ? C_GREEN : C_MUTED);
        stateTitle.setTextSize(15);
        stateTitle.setTypeface(Typeface.DEFAULT_BOLD);
        statusBox.addView(stateTitle);
        TextView stateDetail = new TextView(this);
        stateDetail.setText(connected
                ? "连接稳定后可随时断开；断开后不会自动重连。"
                : "点击连接电脑，或检查手机和电脑是否在同一 Wi-Fi。");
        stateDetail.setTextColor(C_MUTED);
        stateDetail.setTextSize(12);
        stateDetail.setPadding(0, dp(4), 0, 0);
        statusBox.addView(stateDetail);
        body.addView(statusBox);

        body.addView(sheetRow("断开连接", "断开后，下次需要手动点击“连接电脑”", () -> {
            if (service != null) service.disconnect();
            toast("已断开，下次连接需手动点击");
        }));

        body.addView(sheetRow("删除配对", "删除后，下次连接需要重新输入电脑配对码", () ->
                showConfirmSheet("删除配对", "删除后，下次连接需要重新输入电脑上的配对码。", "删除", () -> {
                    Prefs.setToken(this, "");
                    if (service != null) service.disconnect();
                    toast("配对信息已删除");
                })));

        body.addView(sheetRow("后台保活设置", "允许电池优化白名单，减少锁屏后被系统清理", () -> {
            try {
                Intent intent = new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS,
                        Uri.parse("package:" + getPackageName()));
                startActivity(intent);
            } catch (Exception e) {
                toast("请到系统设置中允许 KeyDeck 后台运行");
            }
        }));

        body.addView(sheetRow("使用说明", "连接步骤、文件传输和常见问题", this::showHelp));
        body.addView(sheetRow("关于 KeyDeck", "版本 " + Protocol.VERSION + " · 反馈与赞助", this::showAboutSheet));

        buildSheet("连接设置管理", "配对、连接和后台保活", body, 80, null, null, null);
    }

    private void copyFeedbackEmail() {
        ClipboardManager manager = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
        if (manager != null) {
            manager.setPrimaryClip(ClipData.newPlainText("email", "Sandy.feedback@outlook.com"));
        }
        toast("反馈邮箱已复制");
    }

    private void showAboutSheet() {
        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);
        TextView version = new TextView(this);
        version.setText("KeyDeck " + Protocol.VERSION + " · 电脑快捷键中枢");
        version.setTextColor(C_TEXT);
        version.setTextSize(13);
        version.setPadding(0, dp(4), 0, dp(4));
        body.addView(version);
        body.addView(sheetRow("问题反馈 / 意见反馈", "Sandy.feedback@outlook.com（点击复制）", this::copyFeedbackEmail));
        body.addView(sheetRow("支持作者", "扫码自愿赞助，不影响任何功能", this::showSponsorSheet));
        final Dialog[] holder = new Dialog[1];
        holder[0] = buildSheet("关于 KeyDeck", "反馈与赞助", body, 78, "关闭",
                () -> { if (holder[0] != null) holder[0].dismiss(); }, null);
    }

    private void showSponsorSheet() {
        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);

        ImageView intro = new ImageView(this);
        intro.setImageResource(R.drawable.sponsor_intro);
        intro.setAdjustViewBounds(true);
        intro.setScaleType(ImageView.ScaleType.FIT_CENTER);
        LinearLayout.LayoutParams introParams = new LinearLayout.LayoutParams(dp(120), dp(120));
        introParams.gravity = Gravity.CENTER_HORIZONTAL;
        introParams.topMargin = dp(4);
        body.addView(intro, introParams);

        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER);
        row.addView(sponsorColumn(R.drawable.sponsor_wechat, "微信"));
        row.addView(sponsorColumn(R.drawable.sponsor_alipay, "支付宝"));
        body.addView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        TextView note = new TextView(this);
        note.setText("扫码赞助，完全自愿。费用用于后续优化与开发新应用，不赞助也不影响任何功能的使用。");
        note.setTextColor(C_MUTED);
        note.setTextSize(12);
        note.setLineSpacing(dp(3), 1f);
        note.setPadding(0, dp(8), 0, dp(4));
        body.addView(note);

        final Dialog[] holder = new Dialog[1];
        holder[0] = buildSheet("支持作者", "自愿赞助，感谢支持", body, 78, "关闭",
                () -> { if (holder[0] != null) holder[0].dismiss(); }, null);
    }

    private View sponsorColumn(int imageRes, String label) {
        LinearLayout column = new LinearLayout(this);
        column.setOrientation(LinearLayout.VERTICAL);
        column.setGravity(Gravity.CENTER_HORIZONTAL);
        LinearLayout.LayoutParams columnParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f);
        columnParams.setMargins(dp(8), dp(6), dp(8), 0);
        column.setLayoutParams(columnParams);

        ImageView image = new ImageView(this);
        image.setImageResource(imageRes);
        image.setAdjustViewBounds(true);
        image.setScaleType(ImageView.ScaleType.FIT_CENTER);
        column.addView(image, new LinearLayout.LayoutParams(dp(150), dp(150)));

        TextView caption = new TextView(this);
        caption.setText(label);
        caption.setTextColor(C_MUTED);
        caption.setTextSize(12);
        caption.setGravity(Gravity.CENTER);
        caption.setPadding(0, dp(6), 0, 0);
        column.addView(caption);
        return column;
    }

    private void showHelp() {
        showInfoSheet("使用说明",
                "1. 先确认电脑端 KeyDeck 已启动。\n\n"
                        + "2. 手机和电脑连接同一个 Wi-Fi（不要使用访客网络或隔离网络）。\n\n"
                        + "3. 在“连接”页输入电脑上的 6 位配对码，或直接扫码。\n\n"
                        + "4. 文本在“文件”页手动发送/读取；快捷键在首页直接点击。\n\n"
                        + "5. 电脑防火墙需要放行 KeyDeck；可在电脑互联页点“防火墙放行”。");
    }

    private boolean requireService() {
        if (service == null) {
            toast("服务正在启动，请稍候");
            return false;
        }
        return true;
    }

    private String readClipboard() {
        try {
            ClipboardManager manager = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
            if (manager == null || !manager.hasPrimaryClip() || manager.getPrimaryClip() == null) return "";
            ClipData clip = manager.getPrimaryClip();
            if (clip.getItemCount() == 0) return "";
            CharSequence text = clip.getItemAt(0).coerceToText(this);
            return text == null ? "" : text.toString();
        } catch (Exception e) {
            return "";
        }
    }

    private void requestRuntimePermissions() {
        List<String> permissions = new ArrayList<>();
        if (Build.VERSION.SDK_INT >= 33
                && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            permissions.add(Manifest.permission.POST_NOTIFICATIONS);
        }
        if (Build.VERSION.SDK_INT >= 31) {
            if (checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED)
                permissions.add(Manifest.permission.BLUETOOTH_CONNECT);
            if (checkSelfPermission(Manifest.permission.BLUETOOTH_ADVERTISE) != PackageManager.PERMISSION_GRANTED)
                permissions.add(Manifest.permission.BLUETOOTH_ADVERTISE);
        }
        if (Build.VERSION.SDK_INT <= 28
                && checkSelfPermission(Manifest.permission.WRITE_EXTERNAL_STORAGE) != PackageManager.PERMISSION_GRANTED) {
            permissions.add(Manifest.permission.WRITE_EXTERNAL_STORAGE);
        }
        if (!permissions.isEmpty()) requestPermissions(permissions.toArray(new String[0]), 200);
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == 200 && service != null) {
            service.restartBle();
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode == REQUEST_SCAN && resultCode == RESULT_OK && data != null) {
            handleQrPayload(data.getStringExtra(QrScanActivity.EXTRA_RESULT));
            return;
        }
        if (requestCode == REQUEST_FILE && resultCode == RESULT_OK && data != null && data.getData() != null) {
            Uri uri = data.getData();
            try {
                getContentResolver().takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION);
            } catch (Exception ignored) {
            }
            if (service != null) {
                service.sendFile(uri);
                fileText.setText("准备发送…");
            } else {
                toast("服务未就绪");
            }
        }
    }

    private void openQrScanner() {
        try {
            startActivityForResult(new Intent(this, QrScanActivity.class), REQUEST_SCAN);
        } catch (Exception e) {
            toast("无法打开相机：" + e.getMessage());
        }
    }

    private void handleQrPayload(String raw) {
        if (raw == null || raw.trim().isEmpty()) {
            toast("二维码内容为空");
            return;
        }
        String value = raw.trim();
        if (value.startsWith("keydeck://")) {
            Uri uri = Uri.parse(value);
            String host = uri.getQueryParameter("host");
            String portText = uri.getQueryParameter("port");
            String code = uri.getQueryParameter("code");
            int port = 47821;
            try {
                if (portText != null) port = Integer.parseInt(portText);
            } catch (Exception ignored) {
            }
            if (host == null || host.isEmpty()) {
                toast("二维码缺少电脑地址");
                return;
            }
            if (service == null) {
                toast("服务正在启动，请稍候");
                return;
            }
            final String targetHost = host;
            final int targetPort = port;
            final String pairCode = code == null ? "" : code;
            Runnable connect = () -> {
                service.connect(targetHost, targetPort, pairCode);
                toast("扫码成功，正在连接 " + targetHost);
            };
            if (!hasWifiTransport()) {
                showMobileDataWarning(connect);
            } else {
                connect.run();
            }
            return;
        }
        if (value.startsWith("http://") || value.startsWith("https://")) {
            final Uri uri = Uri.parse(value);
            showConfirmSheet("这是网页版二维码",
                    "这个二维码用于手机浏览器，不需要安装 App。\n\n要现在用浏览器打开吗？",
                    "打开浏览器", () -> {
                        try {
                            startActivity(new Intent(Intent.ACTION_VIEW, uri));
                        } catch (Exception e) {
                            toast("无法打开浏览器");
                        }
                    });
            return;
        }
        toast("不是 KeyDeck 的配对二维码");
    }

    @Override
    public void onState(String state, String detail, boolean connected) {
        runOnUiThread(() -> {
            if (LinkService.STATE_CONNECTED.equals(state) || LinkService.STATE_ERROR.equals(state)) {
                pairingAwaitingResult = false;
            }
            updateLastLabel();
            if (statusTitle == null) return;
            if (LinkService.STATE_CONNECTED.equals(state)) {
                autoStopNoticeShown = false;
                statusDot.setTextColor(C_GREEN);
                statusTitle.setText("已连接" + (detail != null && detail.startsWith("已连接 ") ? " · " + detail.substring(4) : ""));
                statusDetail.setText("连接正常");
                connectButton.setText("断开连接");
                connectButton.setBackground(rounded(C_CARD, dp(12), C_LINE, 1));
                connectButton.setTextColor(C_TEXT);
            } else if (LinkService.STATE_CONNECTING.equals(state) || LinkService.STATE_RECONNECTING.equals(state)) {
                statusDot.setTextColor(C_ACCENT);
                statusTitle.setText(LinkService.STATE_CONNECTING.equals(state) ? "正在连接…" : "正在重连…");
                statusDetail.setText(detail == null ? "" : detail);
                connectButton.setText("取消");
                connectButton.setBackground(rounded(C_ACCENT_SOFT, dp(12), C_LINE, 1));
                connectButton.setTextColor(C_ACCENT);
            } else if (LinkService.STATE_ERROR.equals(state)) {
                statusDot.setTextColor(C_RED);
                statusTitle.setText("连接需要处理");
                statusDetail.setText(detail == null ? "请重新连接" : detail);
                connectButton.setText("重新连接");
                connectButton.setBackground(rounded(C_ACCENT, dp(12), C_ACCENT, 0));
                connectButton.setTextColor(Color.WHITE);
                if (detail != null && detail.startsWith("连续")) {
                    if (!autoStopNoticeShown) {
                        autoStopNoticeShown = true;
                        showInfoSheet("已停止自动连接", detail);
                    }
                }
            } else {
                statusDot.setTextColor(C_MUTED);
                statusTitle.setText("未连接");
                statusDetail.setText(detail == null || detail.isEmpty() ? "点击下方按钮连接电脑" : detail);
                connectButton.setText("连接电脑");
                connectButton.setBackground(rounded(C_ACCENT, dp(12), C_ACCENT, 0));
                connectButton.setTextColor(Color.WHITE);
            }
        });
    }

    @Override
    public void onClipboard(String text, String source) {
        runOnUiThread(() -> {
            if (text == null) return;
            if (textTransferInput != null) textTransferInput.setText(text);
            statusDetail.setText("已收到" + source + "文本，可长按粘贴或直接发送");
        });
    }

    @Override
    public void onToast(String text) {
        // The service already shows the toast. Keep this callback for future UI use.
    }

    @Override
    public void onRemoteText(String text) {
        runOnUiThread(() -> {
            if (textTransferInput != null) textTransferInput.setText(text);
            if (statusDetail != null) statusDetail.setText("已收到电脑文本");
        });
    }

    @Override
    public void onAppsChanged() {
        runOnUiThread(() -> toast("电脑应用标签已更新"));
    }

    @Override
    public void onPairingRequired(String host, int port, String message) {
        runOnUiThread(() -> showPairingDialog(host, port, message));
    }

    @Override
    public void onFileProgress(String name, long transferred, long total, boolean done, boolean failed, boolean receive) {
        runOnUiThread(() -> {
            if (fileText == null) return;
            int percent = total <= 0 ? 0 : (int) Math.min(100, transferred * 100 / total);
            fileProgress.setProgress(percent);
            String prefix = receive ? "接收 " : "发送 ";
            if (failed) {
                fileText.setText(prefix + name + " · 失败");
            } else if (done) {
                fileText.setText(prefix + name + " · 完成（" + Protocol.humanSize(total > 0 ? total : transferred) + "）");
            } else {
                fileText.setText(prefix + name + " · " + Protocol.humanSize(transferred) + " / " + Protocol.humanSize(total));
            }
        });
    }

    private TextView sheetLabel(String text) {
        TextView view = new TextView(this);
        view.setText(text);
        view.setTextColor(C_TEXT);
        view.setTextSize(12);
        view.setTypeface(Typeface.DEFAULT_BOLD);
        view.setPadding(0, dp(12), 0, dp(6));
        return view;
    }

    private void styleField(EditText view) {
        view.setTextColor(C_TEXT);
        view.setHintTextColor(C_MUTED);
        view.setTextSize(14);
        view.setPadding(dp(14), dp(11), dp(14), dp(11));
        view.setBackground(rounded(0xFFFFFFFF, dp(12), C_LINE, 1));
    }

    private static final class ChoiceState {
        TextView label;
        LinearLayout block;
        LinearLayout row;
        TextView value;
        String[] labels;
        String[] values;
        int index;
    }

    private interface ChoiceListener {
        void onPick(int index);
    }

    private void showChoiceSheet(String title, String[] labels, int selected, final ChoiceListener picked) {
        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);
        body.setPadding(0, dp(2), 0, dp(4));
        final Dialog[] holder = new Dialog[1];
        for (int i = 0; i < labels.length; i++) {
            final int index = i;
            TextView row = new TextView(this);
            row.setText((i == selected ? "✓   " : "     ") + labels[i]);
            row.setTextColor(i == selected ? C_ACCENT : C_TEXT);
            row.setTextSize(14);
            row.setPadding(dp(14), dp(13), dp(14), dp(13));
            row.setBackground(rounded(i == selected ? C_ACCENT_SOFT : C_CARD, dp(12),
                    i == selected ? C_ACCENT : C_LINE, i == selected ? 1 : 0));
            LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
            params.topMargin = dp(6);
            row.setOnClickListener(v -> {
                if (holder[0] != null) holder[0].dismiss();
                picked.onPick(index);
            });
            body.addView(row, params);
        }
        holder[0] = buildSheet(title, null, body, 62, null, null, null);
    }

    private ChoiceState choiceBlock(LinearLayout body, String title, String initial,
                                    View.OnClickListener click) {
        ChoiceState state = new ChoiceState();
        state.label = sheetLabel(title);
        body.addView(state.label);
        state.block = new LinearLayout(this);
        state.block.setOrientation(LinearLayout.VERTICAL);
        LinearLayout row = new LinearLayout(this);
        state.row = row;
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setPadding(dp(14), dp(11), dp(12), dp(11));
        row.setBackground(rounded(C_CARD, dp(12), C_LINE, 1));
        state.value = new TextView(this);
        state.value.setText(initial);
        state.value.setTextColor(C_TEXT);
        state.value.setTextSize(14);
        row.addView(state.value, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        TextView arrow = new TextView(this);
        arrow.setText("›");
        arrow.setTextColor(C_MUTED);
        arrow.setTextSize(20);
        row.addView(arrow);
        row.setOnClickListener(click);
        state.block.addView(row, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        body.addView(state.block);
        return state;
    }

    private int currentImeHeight(View view) {
        if (Build.VERSION.SDK_INT >= 30) {
            WindowInsets insets = view.getRootWindowInsets();
            if (insets != null) {
                int ime = insets.getInsets(WindowInsets.Type.ime()).bottom;
                if (ime > 0) return ime;
            }
        }
        Rect visible = new Rect();
        view.getWindowVisibleDisplayFrame(visible);
        int screenHeight = view.getRootView().getHeight();
        return Math.max(0, screenHeight - visible.bottom);
    }

    private Dialog buildSheet(String titleText, String subtitleText, LinearLayout body,
                              int heightPercent, String primaryText, final Runnable onPrimary,
                              final Runnable onDelete) {
        final Dialog dialog = new Dialog(this);
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE);
        dialog.setCanceledOnTouchOutside(true);
        Window window = dialog.getWindow();
        if (window != null) {
            window.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
            window.addFlags(WindowManager.LayoutParams.FLAG_DIM_BEHIND);
            window.setDimAmount(0.32f);
            window.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE);
        }

        final FrameLayout shell = new FrameLayout(this);
        shell.setBackgroundColor(Color.TRANSPARENT);
        final LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        GradientDrawable background = new GradientDrawable();
        background.setColor(C_CARD);
        float r = dp(22);
        background.setCornerRadii(new float[]{r, r, r, r, 0, 0, 0, 0});
        background.setStroke(dp(1), C_LINE);
        root.setBackground(background);
        root.setPadding(dp(20), dp(8), dp(20), dp(24));
        root.setClickable(true);

        final int screenHeight = getResources().getDisplayMetrics().heightPixels;
        int requested = heightPercent <= 0 ? ViewGroup.LayoutParams.WRAP_CONTENT
                : Math.min((int) (screenHeight * 0.96f), (int) (screenHeight * heightPercent / 100f));
        final FrameLayout.LayoutParams rootParams = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, requested, Gravity.BOTTOM);
        shell.addView(root, rootParams);
        shell.setOnClickListener(v -> dialog.dismiss());

        final LinearLayout header = new LinearLayout(this);
        header.setOrientation(LinearLayout.VERTICAL);
        header.setPadding(0, dp(2), 0, dp(2));
        root.addView(header, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        View handle = new View(this);
        handle.setBackground(rounded(0xFFCBD5E1, dp(2), 0, 0));
        LinearLayout.LayoutParams handleParams = new LinearLayout.LayoutParams(dp(38), dp(4));
        handleParams.gravity = Gravity.CENTER_HORIZONTAL;
        handleParams.bottomMargin = dp(12);
        header.addView(handle, handleParams);

        TextView title = new TextView(this);
        title.setText(titleText);
        title.setTextColor(C_TEXT);
        title.setTextSize(20);
        title.setTypeface(Typeface.DEFAULT_BOLD);
        header.addView(title);

        if (subtitleText != null && !subtitleText.isEmpty()) {
            TextView subtitle = new TextView(this);
            subtitle.setText(subtitleText);
            subtitle.setTextColor(C_MUTED);
            subtitle.setTextSize(12);
            subtitle.setPadding(0, dp(4), 0, dp(10));
            header.addView(subtitle);
        }

        if (heightPercent <= 0) {
            root.addView(body, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        } else {
            ScrollView scroll = new ScrollView(this);
            scroll.setFillViewport(false);
            scroll.setClipToPadding(false);
            scroll.setFocusable(true);
            scroll.setFocusableInTouchMode(true);
            scroll.addView(body, new ScrollView.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
            root.addView(scroll, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));
        }

        LinearLayout actions = new LinearLayout(this);
        actions.setGravity(Gravity.CENTER_VERTICAL);
        actions.setPadding(0, dp(10), 0, 0);
        root.addView(actions, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        if (onDelete != null) {
            TextView delete = new TextView(this);
            delete.setText("删除");
            delete.setTextColor(C_RED);
            delete.setTextSize(14);
            delete.setTypeface(Typeface.DEFAULT_BOLD);
            delete.setPadding(dp(4), dp(10), dp(14), dp(10));
            delete.setClickable(true);
            delete.setFocusable(true);
            delete.setOnClickListener(v -> {
                dialog.dismiss();
                onDelete.run();
            });
            actions.addView(delete);
        }

        View spacer = new View(this);
        actions.addView(spacer, new LinearLayout.LayoutParams(0, 1, 1f));

        TextView cancel = new TextView(this);
        cancel.setText(onPrimary == null ? "关闭" : "取消");
        cancel.setTextColor(C_MUTED);
        cancel.setTextSize(14);
        cancel.setTypeface(Typeface.DEFAULT_BOLD);
        cancel.setGravity(Gravity.CENTER);
        cancel.setPadding(dp(16), dp(11), dp(16), dp(11));
        cancel.setOnClickListener(v -> dialog.dismiss());
        actions.addView(cancel);

        if (onPrimary != null) {
            TextView primary = new TextView(this);
            primary.setText(primaryText);
            primary.setTextColor(Color.WHITE);
            primary.setTextSize(14);
            primary.setTypeface(Typeface.DEFAULT_BOLD);
            primary.setGravity(Gravity.CENTER);
            primary.setPadding(dp(20), dp(11), dp(20), dp(11));
            primary.setBackground(rounded(C_ACCENT, dp(12), C_ACCENT, 0));
            primary.setOnClickListener(v -> onPrimary.run());
            LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
            params.leftMargin = dp(8);
            actions.addView(primary, params);
        }

        dialog.setContentView(shell);
        dialog.show();
        Window shown = dialog.getWindow();
        if (shown != null) {
            shown.setGravity(Gravity.BOTTOM);
            shown.setLayout(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT);
            shown.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE);
            // When the app goes to background, drop dialog focus so Android does
            // not restore/scroll to the old input when the app returns.
            shown.getDecorView().setOnFocusChangeListener((v, hasFocus) -> {
                if (!hasFocus) {
                    View focused = dialog.getCurrentFocus();
                    if (focused != null) focused.clearFocus();
                }
            });
        }

        if (requested > 0) {
            final int baseHeight = requested;
            final int[] lastIme = {-1};
            final ViewTreeObserver.OnGlobalLayoutListener imeListener = () -> {
                int ime = currentImeHeight(shell);
                if (ime == lastIme[0]) return;
                lastIme[0] = ime;
                if (ime > dp(80)) {
                    int available = Math.max(dp(260), screenHeight - ime - dp(8));
                    rootParams.height = Math.min(baseHeight, available);
                    rootParams.bottomMargin = ime;
                } else {
                    rootParams.height = baseHeight;
                    rootParams.bottomMargin = 0;
                }
                root.setLayoutParams(rootParams);
            };
            shell.getViewTreeObserver().addOnGlobalLayoutListener(imeListener);
            dialog.setOnDismissListener(d -> {
                try {
                    shell.getViewTreeObserver().removeOnGlobalLayoutListener(imeListener);
                } catch (Exception ignored) {
                }
            });
        }

        if (requested > 0) {
            // Slide the sheet up from the bottom when it opens.
            root.setTranslationY(requested);
            root.post(() -> root.animate()
                    .translationY(0f)
                    .setDuration(280)
                    .setInterpolator(new DecelerateInterpolator())
                    .start());
        }

        final int[] downY = {0};
        final int[] startHeight = {requested};
        final int maxHeight = (int) (screenHeight * 0.96f);
        // No minimum height while dragging: pulling the sheet far enough down
        // closes it with a shrink-to-bottom animation instead of clamping.
        final int collapseThreshold = Math.max(dp(120), (int) (screenHeight * 0.18f));
        final boolean[] dragging = {false};
        final boolean[] moved = {false};
        header.setOnTouchListener((v, event) -> {
            if (rootParams.height == ViewGroup.LayoutParams.WRAP_CONTENT) return false;
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                    downY[0] = (int) event.getRawY();
                    startHeight[0] = rootParams.height;
                    dragging[0] = true;
                    moved[0] = false;
                    return true;
                case MotionEvent.ACTION_MOVE: {
                    int delta = downY[0] - (int) event.getRawY();
                    if (Math.abs(delta) > dp(4)) moved[0] = true;
                    int next = Math.max(0, Math.min(maxHeight, startHeight[0] + delta));
                    rootParams.height = next;
                    root.setLayoutParams(rootParams);
                    return true;
                }
                case MotionEvent.ACTION_UP:
                case MotionEvent.ACTION_CANCEL:
                    dragging[0] = false;
                    if (!moved[0]) return true;
                    if (rootParams.height < collapseThreshold) {
                        collapseSheet(root, rootParams, dialog);
                    }
                    return true;
                default:
                    return true;
            }
        });
        return dialog;
    }

    private void collapseSheet(final View sheet, final FrameLayout.LayoutParams params, final Dialog dialog) {
        int start = Math.max(0, params.height);
        ValueAnimator animator = ValueAnimator.ofInt(start, 0);
        animator.setDuration(220);
        animator.setInterpolator(new AccelerateInterpolator());
        animator.addUpdateListener(a -> {
            params.height = (int) a.getAnimatedValue();
            sheet.setLayoutParams(params);
        });
        animator.addListener(new AnimatorListenerAdapter() {
            @Override
            public void onAnimationEnd(Animator animation) {
                try {
                    dialog.dismiss();
                } catch (Exception ignored) {
                }
            }
        });
        animator.start();
    }

    private View sheetRow(String titleText, String detailText, Runnable action) {
        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setPadding(dp(14), dp(13), dp(12), dp(13));
        row.setBackground(rounded(0xFFFFFFFF, dp(14), C_LINE, 1));
        LinearLayout.LayoutParams rowParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        rowParams.topMargin = dp(8);
        row.setLayoutParams(rowParams);

        LinearLayout texts = new LinearLayout(this);
        texts.setOrientation(LinearLayout.VERTICAL);
        row.addView(texts, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

        TextView title = new TextView(this);
        title.setText(titleText);
        title.setTextColor(C_TEXT);
        title.setTextSize(14);
        title.setTypeface(Typeface.DEFAULT_BOLD);
        texts.addView(title);

        TextView detail = new TextView(this);
        detail.setText(detailText);
        detail.setTextColor(C_MUTED);
        detail.setTextSize(12);
        detail.setPadding(0, dp(3), 0, 0);
        texts.addView(detail);

        TextView arrow = new TextView(this);
        arrow.setText("›");
        arrow.setTextColor(C_MUTED);
        arrow.setTextSize(20);
        arrow.setPadding(dp(10), 0, 0, 0);
        row.addView(arrow);
        row.setOnClickListener(v -> action.run());
        return row;
    }

    private LinearLayout card() {
        LinearLayout layout = new LinearLayout(this);
        layout.setOrientation(LinearLayout.VERTICAL);
        layout.setBackground(rounded(C_CARD, dp(16), C_LINE, 1));
        return layout;
    }

    private View withMargins(View view) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        params.topMargin = dp(12);
        view.setLayoutParams(params);
        return view;
    }

    private TextView cardTitle(String text) {
        TextView view = new TextView(this);
        view.setText(text);
        view.setTextColor(C_TEXT);
        view.setTextSize(16);
        view.setTypeface(Typeface.DEFAULT_BOLD);
        return view;
    }

    private TextView actionButton(String text, boolean primary) {
        TextView view = new TextView(this);
        view.setText(text);
        view.setTextColor(primary ? Color.WHITE : C_ACCENT);
        view.setTextSize(13);
        view.setTypeface(Typeface.DEFAULT_BOLD);
        view.setGravity(Gravity.CENTER);
        view.setPadding(dp(12), dp(12), dp(12), dp(12));
        view.setBackground(primary ? rounded(C_ACCENT, dp(12), C_ACCENT, 0)
                : rounded(C_ACCENT_SOFT, dp(12), C_LINE, 1));
        view.setClickable(true);
        view.setFocusable(true);
        return view;
    }

    private GradientDrawable rounded(int color, int radius, int strokeColor, int strokeWidth) {
        GradientDrawable drawable = new GradientDrawable();
        drawable.setColor(color);
        drawable.setCornerRadius(radius);
        if (strokeWidth > 0) drawable.setStroke(strokeWidth, strokeColor);
        return drawable;
    }

    private int dp(int value) {
        return (int) (value * getResources().getDisplayMetrics().density + 0.5f);
    }

    private void toast(String text) {
        if (text != null) Toast.makeText(this, text, Toast.LENGTH_SHORT).show();
    }
}
