package com.desklink.app;

import android.content.Context;
import android.content.SharedPreferences;
import android.os.Build;

import java.security.SecureRandom;

public final class Prefs {
    private static final String NAME = "desklink";

    private Prefs() {
    }

    public static SharedPreferences get(Context context) {
        return context.getSharedPreferences(NAME, Context.MODE_PRIVATE);
    }

    public static String deviceId(Context context) {
        SharedPreferences sp = get(context);
        String id = sp.getString("device_id", null);
        if (id == null || id.length() < 6) {
            SecureRandom random = new SecureRandom();
            StringBuilder sb = new StringBuilder(12);
            String hex = "0123456789abcdef";
            for (int i = 0; i < 12; i++) sb.append(hex.charAt(random.nextInt(16)));
            id = sb.toString();
            sp.edit().putString("device_id", id).apply();
        }
        return id;
    }

    public static String deviceName() {
        String model = Build.MODEL == null ? "Android" : Build.MODEL;
        return model.length() > 40 ? model.substring(0, 40) : model;
    }

    public static String token(Context context) {
        return get(context).getString("token", "");
    }

    public static void setToken(Context context, String token) {
        get(context).edit().putString("token", token == null ? "" : token).apply();
    }

    public static String lastHost(Context context) {
        return get(context).getString("last_host", "");
    }

    public static int lastPort(Context context) {
        return get(context).getInt("last_port", Protocol.PORT);
    }

    public static String lastServerName(Context context) {
        return get(context).getString("last_server", "");
    }

    public static void rememberServer(Context context, String host, int port, String name, String token) {
        SharedPreferences.Editor editor = get(context).edit()
                .putString("last_host", host == null ? "" : host)
                .putInt("last_port", port)
                .putString("last_server", name == null ? "" : name);
        if (token != null && token.length() > 0) editor.putString("token", token);
        editor.apply();
    }

    public static boolean bleEnabled(Context context) {
        return get(context).getBoolean("ble_enabled", true);
    }

    public static void setBleEnabled(Context context, boolean enabled) {
        get(context).edit().putBoolean("ble_enabled", enabled).apply();
    }

    public static boolean autoReconnect(Context context) {
        return get(context).getBoolean("auto_reconnect", true);
    }

    public static void setAutoReconnect(Context context, boolean enabled) {
        get(context).edit().putBoolean("auto_reconnect", enabled).apply();
    }

    public static boolean autoClipboard(Context context) {
        return get(context).getBoolean("auto_clipboard", false);
    }

    public static void setAutoClipboard(Context context, boolean enabled) {
        get(context).edit().putBoolean("auto_clipboard", enabled).apply();
    }

    public static String appsJson(Context context) {
        return get(context).getString("pc_apps", "[]");
    }

    public static void setAppsJson(Context context, String json) {
        get(context).edit().putString("pc_apps", json == null ? "[]" : json).apply();
    }
}
