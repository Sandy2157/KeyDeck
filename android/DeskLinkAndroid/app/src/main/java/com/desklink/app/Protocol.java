package com.desklink.app;

import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;

public final class Protocol {
    public static final int PORT = 47821;
    public static final int DISCOVERY_PORT = 47822;
    public static final int MAX_FRAME = 4 * 1024 * 1024;
    public static final int MAX_CLIPBOARD = 2 * 1024 * 1024;
    public static final String VERSION = "1.0.0";
    public static final String DISCOVERY_PROBE = "DESKLINK_DISCOVER_V1";

    private Protocol() {
    }

    public static JSONObject read(DataInputStream in) throws IOException {
        int length;
        try {
            length = in.readInt();
        } catch (EOFException e) {
            throw e;
        }
        if (length <= 0 || length > MAX_FRAME) throw new IOException("非法帧长度: " + length);
        byte[] data = new byte[length];
        in.readFully(data);
        try {
            return new JSONObject(new String(data, StandardCharsets.UTF_8));
        } catch (Exception e) {
            throw new IOException("帧不是合法 JSON", e);
        }
    }

    public static void write(DataOutputStream out, JSONObject obj) throws IOException {
        byte[] data = obj.toString().getBytes(StandardCharsets.UTF_8);
        if (data.length > MAX_FRAME) throw new IOException("帧过大");
        out.writeInt(data.length);
        out.write(data);
        out.flush();
    }

    public static byte[] readExactly(InputStream in, int count) throws IOException {
        byte[] data = new byte[count];
        int offset = 0;
        while (offset < count) {
            int read = in.read(data, offset, count - offset);
            if (read <= 0) throw new EOFException("连接已断开");
            offset += read;
        }
        return data;
    }

    public static JSONObject message(String type) {
        JSONObject obj = new JSONObject();
        try {
            obj.put("type", type);
        } catch (Exception ignored) {
        }
        return obj;
    }

    public static JSONObject message(String type, String key, Object value) {
        JSONObject obj = message(type);
        try {
            obj.put(key, value);
        } catch (Exception ignored) {
        }
        return obj;
    }

    public static String safeName(String name) {
        if (name == null || name.trim().isEmpty()) name = "file";
        name = name.replaceAll("[\\\\/:*?\"<>|\\r\\n]", "_").trim();
        if (name.length() == 0) name = "file";
        if (name.length() > 160) name = name.substring(name.length() - 160);
        return name;
    }

    public static String humanSize(long bytes) {
        String[] units = {"B", "KB", "MB", "GB", "TB"};
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.length - 1) {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? ((long) value) + " B" : String.format(java.util.Locale.US, "%.1f %s", value, units[unit]);
    }

    public static byte[] readAll(InputStream in) throws IOException {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        byte[] buffer = new byte[8192];
        int read;
        while ((read = in.read(buffer)) > 0) out.write(buffer, 0, read);
        return out.toByteArray();
    }
}
