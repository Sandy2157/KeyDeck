package com.desklink.app;

import android.content.Context;
import android.net.wifi.WifiManager;
import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InterfaceAddress;
import java.net.NetworkInterface;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Enumeration;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class DiscoveryClient {
    public interface Callback {
        void onFound(String name, String host, int port, boolean pairing);
        void onFinished();
    }

    private final Context context;
    private final ExecutorService executor = Executors.newSingleThreadExecutor();
    private final Handler main = new Handler(Looper.getMainLooper());
    private volatile boolean stopped;
    private DatagramSocket socket;
    private WifiManager.MulticastLock multicastLock;

    public DiscoveryClient(Context context) {
        this.context = context.getApplicationContext();
    }

    public static String[] findServer(Context context, int timeoutMs) {
        DatagramSocket socket = null;
        WifiManager.MulticastLock lock = null;
        try {
            WifiManager wifi = (WifiManager) context.getApplicationContext().getSystemService(Context.WIFI_SERVICE);
            if (wifi != null) {
                lock = wifi.createMulticastLock("desklink-rediscover");
                lock.setReferenceCounted(false);
                lock.acquire();
            }
            socket = new DatagramSocket();
            socket.setBroadcast(true);
            socket.setSoTimeout(400);
            byte[] probe = Protocol.DISCOVERY_PROBE.getBytes(StandardCharsets.US_ASCII);
            for (InetAddress target : staticBroadcastTargets()) {
                try {
                    socket.send(new DatagramPacket(probe, probe.length, target, Protocol.DISCOVERY_PORT));
                } catch (Exception ignored) {
                }
            }
            long end = System.currentTimeMillis() + timeoutMs;
            byte[] buffer = new byte[4096];
            while (System.currentTimeMillis() < end) {
                try {
                    DatagramPacket packet = new DatagramPacket(buffer, buffer.length);
                    socket.receive(packet);
                    JSONObject obj = new JSONObject(new String(packet.getData(), packet.getOffset(),
                            packet.getLength(), StandardCharsets.UTF_8));
                    if (!"DESKLINK".equals(obj.optString("magic"))) continue;
                    return new String[]{
                            packet.getAddress().getHostAddress(),
                            String.valueOf(obj.optInt("port", Protocol.PORT)),
                            obj.optString("name", "电脑")
                    };
                } catch (Exception ignored) {
                }
            }
        } catch (Exception ignored) {
        } finally {
            try { if (socket != null) socket.close(); } catch (Exception ignored) { }
            if (lock != null) {
                try { if (lock.isHeld()) lock.release(); } catch (Exception ignored) { }
            }
        }
        return null;
    }

    private static List<InetAddress> staticBroadcastTargets() {
        List<InetAddress> list = new ArrayList<>();
        try {
            list.add(InetAddress.getByName("255.255.255.255"));
            Enumeration<NetworkInterface> interfaces = NetworkInterface.getNetworkInterfaces();
            while (interfaces.hasMoreElements()) {
                NetworkInterface ni = interfaces.nextElement();
                if (!ni.isUp() || ni.isLoopback()) continue;
                for (InterfaceAddress address : ni.getInterfaceAddresses()) {
                    InetAddress broadcast = address.getBroadcast();
                    if (broadcast != null && !list.contains(broadcast)) list.add(broadcast);
                }
            }
        } catch (Exception ignored) {
        }
        return list;
    }

    public void start(final Callback callback) {
        stopped = false;
        executor.execute(() -> {
            Set<String> seen = new HashSet<>();
            try {
                WifiManager wifi = (WifiManager) context.getApplicationContext().getSystemService(Context.WIFI_SERVICE);
                if (wifi != null) {
                    multicastLock = wifi.createMulticastLock("desklink-discovery");
                    multicastLock.setReferenceCounted(false);
                    multicastLock.acquire();
                }
                socket = new DatagramSocket();
                socket.setBroadcast(true);
                socket.setSoTimeout(600);
                byte[] probe = Protocol.DISCOVERY_PROBE.getBytes(StandardCharsets.US_ASCII);

                List<InetAddress> targets = broadcastTargets();
                for (InetAddress target : targets) {
                    try {
                        socket.send(new DatagramPacket(probe, probe.length, target, Protocol.DISCOVERY_PORT));
                    } catch (Exception ignored) {
                    }
                }

                long end = System.currentTimeMillis() + 2600;
                byte[] buffer = new byte[4096];
                while (!stopped && System.currentTimeMillis() < end) {
                    try {
                        DatagramPacket packet = new DatagramPacket(buffer, buffer.length);
                        socket.receive(packet);
                        String json = new String(packet.getData(), packet.getOffset(), packet.getLength(), StandardCharsets.UTF_8);
                        JSONObject obj = new JSONObject(json);
                        if (!"DESKLINK".equals(obj.optString("magic"))) continue;
                        String host = packet.getAddress().getHostAddress();
                        int port = obj.optInt("port", Protocol.PORT);
                        String key = host + ":" + port;
                        if (!seen.add(key)) continue;
                        String name = obj.optString("name", "电脑");
                        boolean pairing = obj.optBoolean("pairing", true);
                        main.post(() -> callback.onFound(name, host, port, pairing));
                    } catch (Exception ignored) {
                    }
                }
            } catch (Exception ignored) {
            } finally {
                closeSocket();
                if (multicastLock != null) {
                    try {
                        if (multicastLock.isHeld()) multicastLock.release();
                    } catch (Exception ignored) {
                    }
                    multicastLock = null;
                }
                main.post(callback::onFinished);
                executor.shutdown();
            }
        });
    }

    private List<InetAddress> broadcastTargets() {
        List<InetAddress> list = new ArrayList<>();
        try {
            list.add(InetAddress.getByName("255.255.255.255"));
            Enumeration<NetworkInterface> interfaces = NetworkInterface.getNetworkInterfaces();
            while (interfaces.hasMoreElements()) {
                NetworkInterface ni = interfaces.nextElement();
                if (!ni.isUp() || ni.isLoopback()) continue;
                for (InterfaceAddress address : ni.getInterfaceAddresses()) {
                    InetAddress broadcast = address.getBroadcast();
                    if (broadcast != null) list.add(broadcast);
                }
            }
        } catch (Exception ignored) {
        }
        return list;
    }

    private void closeSocket() {
        try {
            if (socket != null) socket.close();
        } catch (Exception ignored) {
        }
        socket = null;
    }

    public void stop() {
        stopped = true;
        closeSocket();
    }
}
