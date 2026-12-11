package com.desklink.app;

import android.content.Context;
import android.content.SharedPreferences;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;

public final class ShortcutStore {
    private static final String KEY = "shortcuts_v1";

    private ShortcutStore() {
    }

    public static List<Shortcut> load(Context context) {
        SharedPreferences sp = Prefs.get(context);
        String raw = sp.getString(KEY, null);
        if (raw == null) {
            List<Shortcut> defaults = defaults();
            save(context, defaults);
            return defaults;
        }
        List<Shortcut> result = new ArrayList<>();
        try {
            JSONArray arr = new JSONArray(raw);
            for (int i = 0; i < arr.length(); i++) {
                JSONObject obj = arr.optJSONObject(i);
                if (obj != null) result.add(Shortcut.fromJson(obj));
            }
        } catch (Exception ignored) {
        }
        if (result.isEmpty()) result = defaults();
        return result;
    }

    public static void save(Context context, List<Shortcut> list) {
        JSONArray arr = new JSONArray();
        for (Shortcut s : list) {
            try {
                arr.put(s.toJson());
            } catch (Exception ignored) {
            }
        }
        Prefs.get(context).edit().putString(KEY, arr.toString()).apply();
    }

    public static List<Shortcut> defaults() {
        List<Shortcut> list = new ArrayList<>();
        list.add(new Shortcut("电脑剪贴板 → 手机", Shortcut.GET_CLIPBOARD, ""));
        list.add(new Shortcut("手机剪贴板 → 电脑", Shortcut.SEND_CLIPBOARD, ""));
        list.add(new Shortcut("粘贴到电脑", Shortcut.PASTE_TO_PC, ""));
        list.add(new Shortcut("打开 B 站", Shortcut.OPEN_URL_PC, "https://www.bilibili.com"));
        list.add(new Shortcut("打开计算器", Shortcut.OPEN_APP_PC, "calc"));
        list.add(new Shortcut("手机打开网页", Shortcut.OPEN_URL_PHONE, "https://www.baidu.com"));
        return list;
    }
}
