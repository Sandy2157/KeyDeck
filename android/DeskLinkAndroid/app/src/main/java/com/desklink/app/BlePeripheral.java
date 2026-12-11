package com.desklink.app;

import android.Manifest;
import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothDevice;
import android.bluetooth.BluetoothGatt;
import android.bluetooth.BluetoothGattCharacteristic;
import android.bluetooth.BluetoothGattDescriptor;
import android.bluetooth.BluetoothGattServer;
import android.bluetooth.BluetoothGattServerCallback;
import android.bluetooth.BluetoothGattService;
import android.bluetooth.BluetoothManager;
import android.bluetooth.BluetoothProfile;
import android.bluetooth.le.AdvertiseCallback;
import android.bluetooth.le.AdvertiseData;
import android.bluetooth.le.AdvertiseSettings;
import android.bluetooth.le.BluetoothLeAdvertiser;
import android.content.Context;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.ParcelUuid;
import android.util.Log;

import java.io.ByteArrayOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.UUID;

/**
 * Android 作为 BLE peripheral。Windows 是 central。
 * 服务/特征 UUID 必须与 Windows BleCentral 完全一致。
 */
public final class BlePeripheral {
    private static final String TAG = "KeyDeckBle";
    public static final UUID SERVICE_UUID = UUID.fromString("6d5f0001-2f6a-4b8e-9f30-6c1d2a7b8c90");
    public static final UUID RX_UUID = UUID.fromString("6d5f0002-2f6a-4b8e-9f30-6c1d2a7b8c90");
    public static final UUID TX_UUID = UUID.fromString("6d5f0003-2f6a-4b8e-9f30-6c1d2a7b8c90");
    private static final UUID CCCD_UUID = UUID.fromString("00002902-0000-1000-8000-00805f9b34fb");
    private static final int MANUFACTURER_ID = 0xFFFF;
    private static final int MAX_ASSEMBLY_BYTES = 64 * 1024;

    public interface Listener {
        void onLog(String message);
        void onMessage(String json, Responder responder);
        void onReset();
    }

    public interface Responder {
        void send(String json);
    }

    private final Context context;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final Object outLock = new Object();
    private final ByteArrayOutputStream assembly = new ByteArrayOutputStream();
    private Listener listener;
    private BluetoothManager manager;
    private BluetoothAdapter adapter;
    private BluetoothGattServer server;
    private BluetoothGattCharacteristic rx;
    private BluetoothGattCharacteristic tx;
    private BluetoothDevice central;
    private BluetoothLeAdvertiser advertiser;
    private volatile boolean started;
    private volatile boolean advertising;
    private volatile boolean notifyEnabled;
    private volatile int mtu = 23;

    public BlePeripheral(Context context) {
        this.context = context.getApplicationContext();
    }

    public void setListener(Listener listener) {
        this.listener = listener;
    }

    public boolean isStarted() {
        return started;
    }

    public void start() {
        if (started) {
            startAdvertising();
            return;
        }
        if (!hasPermissions()) {
            log("BLE 权限不足，跳过蓝牙备用通道");
            return;
        }
        try {
            manager = (BluetoothManager) context.getSystemService(Context.BLUETOOTH_SERVICE);
            if (manager == null) {
                log("设备不支持蓝牙");
                return;
            }
            adapter = manager.getAdapter();
            if (adapter == null || !adapter.isEnabled()) {
                log("蓝牙未开启，跳过 BLE 备用通道");
                return;
            }
            server = manager.openGattServer(context, callback);
            if (server == null) {
                log("打开 BLE GATT Server 失败");
                return;
            }

            BluetoothGattService service = new BluetoothGattService(SERVICE_UUID, BluetoothGattService.SERVICE_TYPE_PRIMARY);

            rx = new BluetoothGattCharacteristic(RX_UUID,
                    BluetoothGattCharacteristic.PROPERTY_WRITE | BluetoothGattCharacteristic.PROPERTY_WRITE_NO_RESPONSE,
                    BluetoothGattCharacteristic.PERMISSION_WRITE);
            tx = new BluetoothGattCharacteristic(TX_UUID,
                    BluetoothGattCharacteristic.PROPERTY_NOTIFY,
                    BluetoothGattCharacteristic.PERMISSION_READ);
            BluetoothGattDescriptor cccd = new BluetoothGattDescriptor(CCCD_UUID,
                    BluetoothGattDescriptor.PERMISSION_READ | BluetoothGattDescriptor.PERMISSION_WRITE);
            tx.addDescriptor(cccd);
            service.addCharacteristic(rx);
            service.addCharacteristic(tx);
            if (!server.addService(service)) {
                log("添加 BLE 服务失败");
                stop();
                return;
            }
            started = true;
            startAdvertising();
            log("BLE 备用通道已就绪");
        } catch (Exception e) {
            log("BLE 启动失败: " + e.getMessage());
            stop();
        }
    }

    public void startAdvertising() {
        if (!started || advertising || adapter == null) return;
        if (!hasPermissions()) return;
        try {
            advertiser = adapter.getBluetoothLeAdvertiser();
            if (advertiser == null) {
                log("此设备不支持 BLE 广播");
                return;
            }
            AdvertiseSettings settings = new AdvertiseSettings.Builder()
                    .setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_LOW_LATENCY)
                    .setTxPowerLevel(AdvertiseSettings.ADVERTISE_TX_POWER_HIGH)
                    .setConnectable(true)
                    .setTimeout(0)
                    .build();

            AdvertiseData data = new AdvertiseData.Builder()
                    .addServiceUuid(new ParcelUuid(SERVICE_UUID))
                    .setIncludeDeviceName(false)
                    .build();

            byte[] id = Prefs.deviceId(context).getBytes(StandardCharsets.US_ASCII);
            AdvertiseData scanResponse = new AdvertiseData.Builder()
                    .addManufacturerData(MANUFACTURER_ID, id)
                    .setIncludeDeviceName(false)
                    .build();

            advertiser.startAdvertising(settings, data, scanResponse, advertiseCallback);
            advertising = true;
        } catch (Exception e) {
            log("BLE 广播失败: " + e.getMessage());
        }
    }

    public void stopAdvertising() {
        try {
            if (advertiser != null && advertising) advertiser.stopAdvertising(advertiseCallback);
        } catch (Exception ignored) {
        }
        advertising = false;
    }

    public void stop() {
        started = false;
        stopAdvertising();
        try {
            if (server != null) server.close();
        } catch (Exception ignored) {
        }
        server = null;
        rx = null;
        tx = null;
        central = null;
        notifyEnabled = false;
        assembly.reset();
    }

    public void disconnectCentral() {
        try {
            if (server != null && central != null) server.cancelConnection(central);
        } catch (Exception ignored) {
        }
        central = null;
        notifyEnabled = false;
    }

    private boolean hasPermissions() {
        if (Build.VERSION.SDK_INT >= 31) {
            return context.checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED
                    && context.checkSelfPermission(Manifest.permission.BLUETOOTH_ADVERTISE) == PackageManager.PERMISSION_GRANTED;
        }
        return true;
    }

    private void log(String message) {
        Log.d(TAG, message);
        final Listener l = listener;
        if (l != null) main.post(() -> l.onLog(message));
    }

    private final AdvertiseCallback advertiseCallback = new AdvertiseCallback() {
        @Override
        public void onStartSuccess(AdvertiseSettings settingsInEffect) {
            Log.d(TAG, "BLE advertising started");
        }

        @Override
        public void onStartFailure(int errorCode) {
            advertising = false;
            String text;
            switch (errorCode) {
                case ADVERTISE_FAILED_DATA_TOO_LARGE: text = "BLE 广播数据过大"; break;
                case ADVERTISE_FAILED_TOO_MANY_ADVERTISERS: text = "BLE 广播实例过多"; break;
                case ADVERTISE_FAILED_ALREADY_STARTED: text = "BLE 广播已启动"; break;
                case ADVERTISE_FAILED_FEATURE_UNSUPPORTED: text = "设备不支持 BLE 广播"; break;
                default: text = "BLE 广播失败(" + errorCode + ")"; break;
            }
            log(text);
        }
    };

    private final BluetoothGattServerCallback callback = new BluetoothGattServerCallback() {
        @Override
        public void onConnectionStateChange(BluetoothDevice device, int status, int newState) {
            if (newState == BluetoothProfile.STATE_CONNECTED) {
                central = device;
                notifyEnabled = false;
                assembly.reset();
                stopAdvertising();
                Listener l = listener;
                if (l != null) main.post(l::onReset);
                log("BLE central 已连接: " + (device == null ? "?" : device.getAddress()));
            } else if (newState == BluetoothProfile.STATE_DISCONNECTED) {
                central = null;
                notifyEnabled = false;
                advertising = false;
                assembly.reset();
                Listener l = listener;
                if (l != null) main.post(l::onReset);
                log("BLE central 已断开");
                main.postDelayed(BlePeripheral.this::startAdvertising, 1200);
            }
        }

        @Override
        public void onMtuChanged(BluetoothDevice device, int newMtu) {
            mtu = Math.max(23, newMtu);
            log("BLE MTU: " + mtu);
        }

        @Override
        public void onCharacteristicWriteRequest(BluetoothDevice device, int requestId,
                                                 BluetoothGattCharacteristic characteristic,
                                                 boolean preparedWrite, boolean responseNeeded,
                                                 int offset, byte[] value) {
            if (responseNeeded && server != null) {
                try {
                    server.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, null);
                } catch (Exception ignored) {
                }
            }
            if (characteristic == null || !RX_UUID.equals(characteristic.getUuid()) || value == null || value.length == 0)
                return;
            handlePacket(value);
        }

        @Override
        public void onDescriptorWriteRequest(BluetoothDevice device, int requestId,
                                             BluetoothGattDescriptor descriptor, boolean preparedWrite,
                                             boolean responseNeeded, int offset, byte[] value) {
            if (CCCD_UUID.equals(descriptor.getUuid()) && value != null && value.length > 0) {
                notifyEnabled = value[0] != 0;
            }
            if (responseNeeded && server != null) {
                try {
                    server.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, null);
                } catch (Exception ignored) {
                }
            }
        }

        @Override
        public void onCharacteristicReadRequest(BluetoothDevice device, int requestId, int offset,
                                                BluetoothGattCharacteristic characteristic) {
            if (server == null) return;
            byte[] value = new byte[0];
            try {
                if (TX_UUID.equals(characteristic.getUuid()) && characteristic.getValue() != null)
                    value = characteristic.getValue();
                server.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, offset, value);
            } catch (Exception ignored) {
            }
        }
    };

    private void handlePacket(byte[] value) {
        int type = value[0] & 0xFF;
        synchronized (assembly) {
            if (type == 0x01 || type == 0x04) assembly.reset();
            if (value.length > 1) {
                if (assembly.size() + value.length - 1 > MAX_ASSEMBLY_BYTES) {
                    assembly.reset();
                    Log.w(TAG, "BLE packet assembly overflow, dropped");
                    return;
                }
                assembly.write(value, 1, value.length - 1);
            }
            if (type == 0x03 || type == 0x04) {
                String json = new String(assembly.toByteArray(), StandardCharsets.UTF_8);
                assembly.reset();
                Listener l = listener;
                if (l != null) {
                    String[] lines = json.split("\n");
                    for (String line : lines) {
                        if (line.trim().isEmpty()) continue;
                        l.onMessage(line.trim(), this::sendJson);
                    }
                }
            }
        }
    }

    public void sendJson(String json) {
        if (json == null) return;
        final BluetoothDevice device = central;
        final BluetoothGattCharacteristic txChar = tx;
        if (device == null || txChar == null || server == null) return;
        if (!notifyEnabled) {
            Log.d(TAG, "BLE notifications not enabled");
            return;
        }
        synchronized (outLock) {
            try {
                byte[] payload = (json + "\n").getBytes(StandardCharsets.UTF_8);
                int chunkSize = Math.max(16, mtu - 4);
                int offset = 0;
                boolean first = true;
                while (offset < payload.length) {
                    int count = Math.min(chunkSize, payload.length - offset);
                    boolean last = offset + count >= payload.length;
                    byte packetType = first && last ? (byte) 0x04 : first ? (byte) 0x01 : last ? (byte) 0x03 : (byte) 0x02;
                    byte[] packet = new byte[count + 1];
                    packet[0] = packetType;
                    System.arraycopy(payload, offset, packet, 1, count);
                    txChar.setValue(packet);
                    server.notifyCharacteristicChanged(device, txChar, false);
                    offset += count;
                    first = false;
                }
            } catch (Exception e) {
                Log.w(TAG, "BLE send failed", e);
            }
        }
    }
}
