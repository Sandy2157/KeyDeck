using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace DeskLink.Core
{
    internal static class AppPaths
    {
        public static readonly string DataDir = ResolveDataDir();

        public static bool IsFallbackDataDir
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DESKLINK_DATA"))) return false;
                string normal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeskLink");
                try
                {
                    return !string.Equals(Path.GetFullPath(DataDir), Path.GetFullPath(normal), StringComparison.OrdinalIgnoreCase);
                }
                catch { return true; }
            }
        }

        private static string ResolveDataDir()
        {
            var candidates = new List<string>();
            string custom = Environment.GetEnvironmentVariable("DESKLINK_DATA");
            if (!string.IsNullOrWhiteSpace(custom)) candidates.Add(custom);
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeskLink"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskLink"));
            candidates.Add(Path.Combine(Path.GetTempPath(), "DeskLink"));
            try { candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DeskLinkData")); } catch { }

            foreach (string candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                if (CanWriteToFolder(candidate)) return candidate;
            }
            return Path.Combine(Path.GetTempPath(), "DeskLink");
        }

        public static string File(string name)
        {
            Directory.CreateDirectory(DataDir);
            return Path.Combine(DataDir, name);
        }

        public static string DefaultReceiveFolder
        {
            get
            {
                string custom = Environment.GetEnvironmentVariable("DESKLINK_RECEIVE");
                if (!string.IsNullOrWhiteSpace(custom)) return custom;
                string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(user)) return Path.Combine(user, "Downloads", "DeskLink");
                return Path.Combine(Path.GetTempPath(), "DeskLink");
            }
        }

        public static bool CanWriteToFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return false;
            string probe = null;
            try
            {
                Directory.CreateDirectory(folder);
                probe = Path.Combine(folder, ".desklink-write-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.WriteByte(1);
                }
                System.IO.File.Delete(probe);
                probe = null;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (probe != null)
                {
                    try { if (System.IO.File.Exists(probe)) System.IO.File.Delete(probe); } catch { }
                }
            }
        }

        private static readonly object WriteGate = new object();

        /// <summary>Writes text to disk atomically (temp file + replace), keeping a .bak copy.</summary>
        public static void AtomicWrite(string path, string text)
        {
            // Settings can be saved from the UI timer and from the network thread
            // at the same time; serialize writes and use a unique temp file.
            lock (WriteGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    System.IO.File.WriteAllText(tmp, text, new UTF8Encoding(false));
                    bool replaced = false;
                    try
                    {
                        if (System.IO.File.Exists(path))
                        {
                            System.IO.File.Replace(tmp, path, path + ".bak", true);
                            replaced = true;
                        }
                    }
                    catch { }
                    if (!replaced) System.IO.File.Copy(tmp, path, true);
                }
                finally
                {
                    try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { }
                }
            }
        }

        /// <summary>Moves a damaged settings/devices file aside so it can be recovered manually.</summary>
        public static void Quarantine(string path)
        {
            try
            {
                if (!System.IO.File.Exists(path)) return;
                string bad = path + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                System.IO.File.Move(path, bad);
                Log.Warn("已保留损坏的文件: " + bad);
            }
            catch { }
        }

        public static string FindWritableReceiveFolder(string preferred)
        {
            var candidates = new List<string>();
            void Add(string value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                string full;
                try { full = Path.GetFullPath(value.Trim()); } catch { return; }
                if (!candidates.Exists(c => string.Equals(c, full, StringComparison.OrdinalIgnoreCase)))
                    candidates.Add(full);
            }

            Add(preferred);
            Add(DefaultReceiveFolder);
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DeskLink"));
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "DeskLink"));
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskLink", "received"));
            Add(Path.Combine(Path.GetTempPath(), "DeskLink", "received"));
            Add(Path.Combine(DataDir, "received"));

            foreach (string candidate in candidates)
            {
                if (CanWriteToFolder(candidate)) return candidate;
            }
            return null;
        }
    }

    internal sealed class AppSettings
    {
        public int Port { get; set; }
        public bool RequirePairing { get; set; }
        public string PairCode { get; set; }
        public string ServerName { get; set; }
        public bool AutoClipboardPush { get; set; }
        public bool AutoClipboardSync { get; set; }
        public string ReceiveFolder { get; set; }
        public bool BleEnabled { get; set; }
        public bool MinimizeToTray { get; set; }
        public bool ShowLinkPage { get; set; }
        public bool AcrylicBlur { get; set; }
        public string DefaultConnectMode { get; set; }
        public bool RunAtStartup { get; set; }
        public bool StartMinimized { get; set; }
        public string LastSeenVersion { get; set; }
        public List<AppEntry> Apps { get; set; }
        public List<HotkeyBinding> Hotkeys { get; set; }

        public AppSettings()
        {
            Port = Protocol.DefaultPort;
            RequirePairing = true;
            PairCode = NewPairCode();
            ServerName = Environment.MachineName;
            AutoClipboardPush = false;
            AutoClipboardSync = false;
            ReceiveFolder = AppPaths.DefaultReceiveFolder;
            BleEnabled = true;
            MinimizeToTray = true;
            ShowLinkPage = true;
            AcrylicBlur = false;
            DefaultConnectMode = "app";
            StartMinimized = false;
            RunAtStartup = false;
            LastSeenVersion = "";
            Apps = new List<AppEntry>();
            Hotkeys = new List<HotkeyBinding>();
        }

        public static string NewPairCode()
        {
            byte[] bytes = new byte[4];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            int value = (BitConverter.ToInt32(bytes, 0) & 0x7fffffff) % 1000000;
            return value.ToString("D6");
        }

        public static AppSettings Load()
        {
            try
            {
                string path = AppPaths.File("settings.json");
                if (File.Exists(path))
                {
                    var loaded = Json.ParseObject(File.ReadAllText(path, Encoding.UTF8));
                    if (loaded != null)
                    {
                        var s = new AppSettings();
                        s.Port = Json.Int(loaded, "Port", s.Port);
                        s.RequirePairing = Json.Bool(loaded, "RequirePairing", s.RequirePairing);
                        s.PairCode = Json.Str(loaded, "PairCode", s.PairCode);
                        s.ServerName = Json.Str(loaded, "ServerName", s.ServerName);
                        // Automatic clipboard sync is intentionally disabled; text transfer is manual.
                        s.AutoClipboardSync = false;
                        s.AutoClipboardPush = false;
                        s.ReceiveFolder = Json.Str(loaded, "ReceiveFolder", s.ReceiveFolder);
                        s.BleEnabled = Json.Bool(loaded, "BleEnabled", s.BleEnabled);
                        s.MinimizeToTray = Json.Bool(loaded, "MinimizeToTray", s.MinimizeToTray);
                        s.ShowLinkPage = Json.Bool(loaded, "ShowLinkPage", true);
                        s.AcrylicBlur = Json.Bool(loaded, "AcrylicBlur", false);
                        s.DefaultConnectMode = Json.Str(loaded, "DefaultConnectMode", "app");
                        s.RunAtStartup = Json.Bool(loaded, "RunAtStartup", s.RunAtStartup);
                        s.StartMinimized = Json.Bool(loaded, "StartMinimized", s.StartMinimized);
                        s.LastSeenVersion = Json.Str(loaded, "LastSeenVersion", "");
                        s.Apps = Json.List<AppEntry>(loaded, "Apps") ?? new List<AppEntry>();
                        s.Hotkeys = Json.List<HotkeyBinding>(loaded, "Hotkeys") ?? new List<HotkeyBinding>();
                        s.Normalize();
                        return s;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取设置失败，使用默认值: " + ex.Message);
                AppPaths.Quarantine(AppPaths.File("settings.json"));
            }
            var fresh = new AppSettings();
            fresh.Normalize();
            fresh.Save();
            return fresh;
        }

        public bool EnsureReceiveFolder()
        {
            string previous = ReceiveFolder;
            string resolved = AppPaths.FindWritableReceiveFolder(ReceiveFolder);
            if (resolved == null)
            {
                Log.Warn("没有找到可写的接收文件夹，文件接收暂时不可用；连接和剪贴板不受影响");
                return false;
            }
            ReceiveFolder = resolved;
            bool changed = false;
            try
            {
                changed = !string.IsNullOrEmpty(previous) &&
                          !string.Equals(Path.GetFullPath(previous), Path.GetFullPath(resolved), StringComparison.OrdinalIgnoreCase);
            }
            catch { changed = true; }
            if (changed) Log.Warn("原接收文件夹不可写，已改用 " + ReceiveFolder);
            return true;
        }

        public void Normalize()
        {
            if (Port < 1024 || Port > 65500) Port = Protocol.DefaultPort;
            // Start-minimized is a one-shot command line flag (used by the startup
            // registry entry), never a persisted setting; clear stale values.
            StartMinimized = false;
            if (string.IsNullOrWhiteSpace(PairCode) || PairCode.Length != 6) PairCode = NewPairCode();
            if (string.IsNullOrWhiteSpace(ServerName)) ServerName = Environment.MachineName;
            if (string.IsNullOrWhiteSpace(ReceiveFolder)) ReceiveFolder = AppPaths.DefaultReceiveFolder;
            if (DefaultConnectMode != "web" && DefaultConnectMode != "app") DefaultConnectMode = "app";
            if (Apps == null) Apps = new List<AppEntry>();
            Apps.RemoveAll(a => a == null || string.IsNullOrWhiteSpace(a.Target));
            foreach (var app in Apps)
            {
                if (string.IsNullOrWhiteSpace(app.Id)) app.Id = Guid.NewGuid().ToString("N");
                if (string.IsNullOrWhiteSpace(app.Label)) app.Label = "应用";
            }
            if (Hotkeys == null) Hotkeys = new List<HotkeyBinding>();
            Hotkeys.RemoveAll(h => h == null);
            if (!Hotkeys.Any(h => string.Equals(h.Label, "防循环卡死", StringComparison.OrdinalIgnoreCase)))
            {
                var emergency = new HotkeyBinding
                {
                    Label = "防循环卡死",
                    Combo = "win+esc",
                    Enabled = true,
                    Protected = true,
                    Actions = new List<HotkeyAction> { new HotkeyAction("disable_hotkey", "__all__") }
                };
                Hotkeys.Add(emergency);
            }
            foreach (var hotkey in Hotkeys)
            {
                if (string.IsNullOrWhiteSpace(hotkey.Id)) hotkey.Id = Guid.NewGuid().ToString("N");
                if (hotkey.Protected || string.Equals(hotkey.Label, "防循环卡死", StringComparison.OrdinalIgnoreCase))
                {
                    hotkey.Protected = true;
                    hotkey.Label = "防循环卡死";
                    hotkey.Enabled = true;
                }
                if (string.IsNullOrWhiteSpace(hotkey.Label)) hotkey.Label = "快捷键";
                if (hotkey.Actions == null) hotkey.Actions = new List<HotkeyAction>();
                foreach (var action in hotkey.Actions)
                {
                    if (action != null && string.Equals(action.Type, "paste", StringComparison.OrdinalIgnoreCase))
                    {
                        action.Type = "key";
                        action.Arg = "ctrl+v";
                    }
                }
            }
            EnsureReceiveFolder();
        }

        public void Save()
        {
            try
            {
                AppPaths.AtomicWrite(AppPaths.File("settings.json"), Json.Serialize(this));
            }
            catch (Exception ex)
            {
                Log.Warn("保存设置失败: " + ex.Message);
            }
        }
    }
}
