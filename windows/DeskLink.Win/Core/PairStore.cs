using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DeskLink.Core
{
    internal sealed class PairedDevice
    {
        public string DeviceId { get; set; }
        public string Name { get; set; }
        public string Token { get; set; }
        public DateTime LastSeenUtc { get; set; }
        public string LastAddress { get; set; }
    }

    internal sealed class PairStore
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, PairedDevice> _devices =
            new Dictionary<string, PairedDevice>(StringComparer.OrdinalIgnoreCase);
        private DateTime _lastSaveUtc = DateTime.MinValue;

        public PairStore()
        {
            Load();
        }

        public PairedDevice Get(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) return null;
            lock (_gate)
            {
                PairedDevice device;
                return _devices.TryGetValue(deviceId, out device) ? Clone(device) : null;
            }
        }

        public bool ValidateToken(string deviceId, string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            var device = Get(deviceId);
            return device != null && FixedTimeEquals(device.Token, token);
        }

        public PairedDevice Upsert(string deviceId, string name, string token, string address)
        {
            if (string.IsNullOrEmpty(deviceId)) throw new ArgumentException("deviceId 为空");
            lock (_gate)
            {
                PairedDevice device;
                if (!_devices.TryGetValue(deviceId, out device))
                {
                    device = new PairedDevice { DeviceId = deviceId };
                    _devices[deviceId] = device;
                }
                if (!string.IsNullOrEmpty(name)) device.Name = name;
                if (!string.IsNullOrEmpty(token)) device.Token = token;
                device.LastSeenUtc = DateTime.UtcNow;
                if (!string.IsNullOrEmpty(address)) device.LastAddress = address;
                SaveLocked();
                return Clone(device);
            }
        }

        public void Touch(string deviceId, string address)
        {
            if (string.IsNullOrEmpty(deviceId)) return;
            lock (_gate)
            {
                PairedDevice device;
                if (_devices.TryGetValue(deviceId, out device))
                {
                    device.LastSeenUtc = DateTime.UtcNow;
                    if (!string.IsNullOrEmpty(address)) device.LastAddress = address;
                    // Last-seen updates arrive with every frame; persist them at most
                    // every few seconds instead of rewriting the file for each message.
                    if ((DateTime.UtcNow - _lastSaveUtc).TotalSeconds >= 5)
                        SaveLocked();
                }
            }
        }

        public void Remove(string deviceId)
        {
            lock (_gate)
            {
                if (_devices.Remove(deviceId)) SaveLocked();
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _devices.Clear();
                SaveLocked();
            }
        }

        public List<PairedDevice> All()
        {
            lock (_gate)
            {
                return _devices.Values.OrderByDescending(d => d.LastSeenUtc).Select(Clone).ToList();
            }
        }

        private void Load()
        {
            try
            {
                string path = AppPaths.File("devices.json");
                if (!File.Exists(path)) return;
                var list = Json.ParseObject("{\"items\":" + File.ReadAllText(path, Encoding.UTF8) + "}");
                if (list == null) return;
                object raw;
                if (!list.TryGetValue("items", out raw)) return;
                // JavaScriptSerializer returns ArrayList for nested arrays (not
                // object[]), and older files may deserialize differently, so
                // accept any enumerable here. Previously this cast silently
                // failed and every restart forgot all paired devices.
                var items = raw as System.Collections.IEnumerable;
                if (items == null) return;
                foreach (var item in items)
                {
                    var dict = item as Dictionary<string, object>;
                    if (dict == null) continue;
                    var d = new PairedDevice
                    {
                        DeviceId = Json.Str(dict, "DeviceId"),
                        Name = Json.Str(dict, "Name"),
                        Token = Json.Str(dict, "Token"),
                        LastAddress = Json.Str(dict, "LastAddress"),
                        LastSeenUtc = ParseDate(Json.Str(dict, "LastSeenUtc"))
                    };
                    if (!string.IsNullOrEmpty(d.DeviceId) && !string.IsNullOrEmpty(d.Token))
                        _devices[d.DeviceId] = d;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取配对列表失败: " + ex.Message);
                AppPaths.Quarantine(AppPaths.File("devices.json"));
            }
        }

        private void SaveLocked()
        {
            try
            {
                AppPaths.AtomicWrite(AppPaths.File("devices.json"), Json.Serialize(_devices.Values.ToList()));
                _lastSaveUtc = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                Log.Warn("保存配对列表失败: " + ex.Message);
            }
        }

        private static DateTime ParseDate(string text)
        {
            if (string.IsNullOrEmpty(text)) return DateTime.MinValue;
            text = text.Trim();
            // Json.Serialize escapes the slashes (/Date(...)/ -> \/Date(...)\/).
            text = text.Replace("\\/", "/");
            // JavaScriptSerializer writes DateTime as /Date(ms)/; DateTime.TryParse
            // cannot read that, which used to make paired devices show 0001-01-01.
            if (text.StartsWith("/Date(", StringComparison.Ordinal) && text.EndsWith(")/", StringComparison.Ordinal))
            {
                string inner = text.Substring(6, text.Length - 8);
                int zone = inner.IndexOfAny(new[] { '+', '-' });
                if (zone > 0) inner = inner.Substring(0, zone);
                long ms;
                if (long.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out ms))
                    return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
            }
            DateTime parsed;
            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed)
                ? parsed.ToUniversalTime()
                : DateTime.MinValue;
        }

        private static PairedDevice Clone(PairedDevice d)
        {
            return new PairedDevice
            {
                DeviceId = d.DeviceId,
                Name = d.Name,
                Token = d.Token,
                LastAddress = d.LastAddress,
                LastSeenUtc = d.LastSeenUtc
            };
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }

    internal static class Tokens
    {
        public static string New()
        {
            byte[] bytes = new byte[32];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var sb = new StringBuilder(64);
            foreach (byte b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    internal static class Log
    {
        public static event Action<string> Message;
        public static void Info(string text) { Raise("INFO", text); }
        public static void Warn(string text) { Raise("WARN", text); }
        public static void Error(string text) { Raise("ERR ", text); }

        private static void Raise(string level, string text)
        {
            var handler = Message;
            if (handler != null)
            {
                try { handler(DateTime.Now.ToString("HH:mm:ss") + " [" + level + "] " + text); }
                catch { }
            }
        }
    }
}
