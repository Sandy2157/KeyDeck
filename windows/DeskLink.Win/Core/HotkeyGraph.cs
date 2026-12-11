using System;
using System.Collections.Generic;
using System.Linq;

namespace DeskLink.Core
{
    /// <summary>
    /// Detects cycles in the "toggle another shortcut" graph.
    /// Cycles are allowed, but the UI warns before saving because a loop can
    /// keep flipping shortcuts and produce surprising repeated actions.
    /// </summary>
    internal static class HotkeyGraph
    {
        public static List<string> FindCycle(HotkeyBinding candidate, IEnumerable<HotkeyBinding> existing)
        {
            if (candidate == null || string.IsNullOrWhiteSpace(candidate.Id)) return null;
            var all = new List<HotkeyBinding>();
            if (existing != null)
                all.AddRange(existing.Where(x => x != null && !string.IsNullOrWhiteSpace(x.Id) &&
                    !string.Equals(x.Id, candidate.Id, StringComparison.OrdinalIgnoreCase)));
            all.Add(candidate);

            var stack = new List<HotkeyBinding>();
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cycle = new List<string>();
            if (Dfs(candidate, all, stack, visiting, cycle))
                return cycle;
            return null;
        }

        public static string Describe(IEnumerable<string> labels)
        {
            return labels == null ? "" : string.Join(" → ", labels.ToArray());
        }

        public static HotkeyBinding ResolveToggleTarget(string value, IEnumerable<HotkeyBinding> all)
        {
            if (string.IsNullOrWhiteSpace(value) || all == null) return null;
            return all.FirstOrDefault(h => h != null &&
                (string.Equals(h.Id, value, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(h.Label, value, StringComparison.OrdinalIgnoreCase)));
        }

        private static string LabelOf(HotkeyBinding binding)
        {
            return string.IsNullOrWhiteSpace(binding.Label) ? "未命名快捷键" : binding.Label;
        }

        private static bool Dfs(HotkeyBinding node, List<HotkeyBinding> all,
            List<HotkeyBinding> stack, HashSet<string> visiting, List<string> cycle)
        {
            stack.Add(node);
            visiting.Add(node.Id);
            if (node.Actions != null)
            {
                foreach (var action in node.Actions)
                {
                    if (action == null) continue;
                    HotkeyBinding next = null;
                    if (string.Equals(action.Type, "toggle_hotkey", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(action.Type, "enable_hotkey", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(action.Type, "disable_hotkey", StringComparison.OrdinalIgnoreCase))
                    {
                        next = ResolveToggleTarget(action.Arg, all);
                    }
                    else if (string.Equals(action.Type, "key", StringComparison.OrdinalIgnoreCase))
                    {
                        uint mods, vk;
                        string error;
                        if (!HotkeyParser.TryParse(action.Arg, out mods, out vk, out error)) continue;
                        string combo = HotkeyParser.Format(mods, vk);
                        next = all.FirstOrDefault(h => h != null &&
                            string.Equals(h.Combo, combo, StringComparison.OrdinalIgnoreCase));
                    }
                    if (next == null || string.IsNullOrWhiteSpace(next.Id)) continue;

                    int at = stack.FindIndex(x => string.Equals(x.Id, next.Id, StringComparison.OrdinalIgnoreCase));
                    if (at >= 0)
                    {
                        cycle.AddRange(stack.Skip(at).Select(LabelOf));
                        cycle.Add(LabelOf(next));
                        return true;
                    }
                    if (visiting.Contains(next.Id)) continue;
                    if (Dfs(next, all, stack, visiting, cycle)) return true;
                }
            }
            stack.RemoveAt(stack.Count - 1);
            visiting.Remove(node.Id);
            return false;
        }
    }
}
