using System;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

namespace DeskLink.Core
{
    internal static class Json
    {
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer
        {
            MaxJsonLength = int.MaxValue,
            RecursionLimit = 200
        };

        public static string Serialize(object value)
        {
            return Serializer.Serialize(value);
        }

        public static Dictionary<string, object> ParseObject(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return Serializer.Deserialize<Dictionary<string, object>>(text);
        }

        public static string Str(Dictionary<string, object> obj, string key, string fallback = "")
        {
            object value;
            if (obj != null && obj.TryGetValue(key, out value) && value != null)
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            return fallback;
        }

        public static long Long(Dictionary<string, object> obj, string key, long fallback = 0)
        {
            object value;
            if (obj != null && obj.TryGetValue(key, out value) && value != null)
            {
                long parsed;
                if (long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out parsed))
                    return parsed;
            }
            return fallback;
        }

        public static int Int(Dictionary<string, object> obj, string key, int fallback = 0)
        {
            return (int)Long(obj, key, fallback);
        }

        public static List<T> List<T>(Dictionary<string, object> obj, string key)
        {
            object value;
            if (obj == null || !obj.TryGetValue(key, out value) || value == null) return null;
            try
            {
                return Serializer.Deserialize<List<T>>(Serializer.Serialize(value));
            }
            catch
            {
                return null;
            }
        }

        public static bool Bool(Dictionary<string, object> obj, string key, bool fallback = false)
        {
            object value;
            if (obj != null && obj.TryGetValue(key, out value) && value != null)
            {
                bool parsed;
                if (bool.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out parsed))
                    return parsed;
            }
            return fallback;
        }
    }
}
