using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace DeskLink.Core
{
    /// <summary>
    /// Short-lived session tokens for the embedded web console. The page must
    /// first exchange the desktop pairing code (or an existing token) for one of
    /// these; the loopback bridge and every HTTP endpoint require it.
    /// </summary>
    internal static class WebSessions
    {
        private static readonly ConcurrentDictionary<string, DateTime> Tokens =
            new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
        private static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

        public static string Create()
        {
            string token = NewToken();
            Tokens[token] = DateTime.UtcNow.Add(Lifetime);
            return token;
        }

        public static bool IsValid(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            DateTime expires;
            if (!Tokens.TryGetValue(token, out expires)) return false;
            if (expires > DateTime.UtcNow) return true;
            DateTime removed;
            Tokens.TryRemove(token, out removed);
            return false;
        }

        public static void Clear()
        {
            Tokens.Clear();
        }

        private static string NewToken()
        {
            byte[] bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var sb = new System.Text.StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
