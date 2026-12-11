using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DeskLink.Core
{
    internal sealed class AppEntry
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string Target { get; set; }

        public AppEntry()
        {
            Id = Guid.NewGuid().ToString("N");
            Label = "应用";
            Target = "";
        }

        public override string ToString()
        {
            return string.IsNullOrEmpty(Label) ? Target : Label;
        }
    }

    internal sealed class HotkeyAction
    {
        public string Type { get; set; }
        public string Arg { get; set; }

        public HotkeyAction()
        {
            Type = "key";
            Arg = "";
        }

        public HotkeyAction(string type, string arg)
        {
            Type = type;
            Arg = arg ?? "";
        }
    }

    internal sealed class HotkeyBinding
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string Combo { get; set; }
        public bool Enabled { get; set; }
        public bool Protected { get; set; }
        public List<HotkeyAction> Actions { get; set; }

        public HotkeyBinding()
        {
            Id = Guid.NewGuid().ToString("N");
            Label = "快捷键";
            Combo = "ctrl+alt+1";
            Enabled = true;
            Actions = new List<HotkeyAction>();
        }
    }

    internal static class ActionCatalog
    {
        public static readonly string[] TypeKeys =
        {
            "key", "open_url", "open_app", "paste_text", "system", "window", "delay",
            "toggle_hotkey", "enable_hotkey", "disable_hotkey", "notify"
        };

        public static readonly string[] TypeLabels =
        {
            "按键组合", "打开网址", "打开应用", "写入剪贴板", "系统命令", "窗口命令", "延迟(毫秒)",
            "切换快捷键", "启用快捷键", "停用快捷键", "电脑通知"
        };

        public static readonly string[] SystemLabels =
        {
            "锁定电脑", "睡眠", "显示桌面", "静音", "音量 +", "音量 -",
            "关闭当前窗口", "任务管理器", "其他（自定义英文指令）"
        };
        public static readonly string[] SystemValues =
        {
            "lock", "sleep", "show_desktop", "mute", "volume_up", "volume_down",
            "close_window", "task_manager", "__custom__"
        };
        public static readonly string[] WindowLabels =
        {
            "左半屏", "右半屏", "最大化", "最小化", "居中", "下一个显示器", "其他（自定义英文指令）"
        };
        public static readonly string[] WindowValues =
        {
            "left", "right", "maximize", "minimize", "center", "next_monitor", "__custom__"
        };

        public static string LabelFor(string type)
        {
            for (int i = 0; i < TypeKeys.Length; i++)
                if (TypeKeys[i] == type) return TypeLabels[i];
            return "未知动作";
        }

        public static string HintFor(string type)
        {
            switch (type)
            {
                case "key": return "例如 ctrl+c、ctrl+shift+s、alt+tab、win+d";
                case "open_url": return "例如 https://www.baidu.com";
                case "open_app": return "应用标签或程序路径，例如 应用1 或 C:\\Windows\\notepad.exe";
                case "paste_text": return "把右侧文本写入 Windows 剪贴板，不会自动粘贴";
                case "system":
                    return "选择常用系统命令；选“其他”可填写多行 cmd 命令";
                case "window":
                    return "选择窗口布局；选“其他”可填 x,y,w,h 或 win+方向键等";
                case "delay": return "毫秒，例如 500";
                case "toggle_hotkey": return "选择要启用/禁用的自定义快捷键；每触发一次切换一次状态";
                case "enable_hotkey": return "要启用的快捷键；可选择“全部快捷键”";
                case "disable_hotkey": return "要停用的快捷键；可选择“全部快捷键”";
                case "notify": return "电脑右下角通知的内容";
                default: return "";
            }
        }
    }

    internal static class HotkeyParser
    {
        public const uint ModAlt = 0x0001;
        public const uint ModControl = 0x0002;
        public const uint ModShift = 0x0004;
        public const uint ModWin = 0x0008;
        public const uint ModNoRepeat = 0x4000;

        public static bool TryParse(string combo, out uint modifiers, out uint key, out string error)
        {
            modifiers = 0;
            key = 0;
            error = null;
            if (string.IsNullOrWhiteSpace(combo))
            {
                error = "快捷键不能为空";
                return false;
            }
            string[] parts = combo.ToLowerInvariant().Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                error = "快捷键格式不正确";
                return false;
            }
            for (int i = 0; i < parts.Length - 1; i++)
            {
                switch (parts[i].Trim())
                {
                    case "ctrl":
                    case "control": modifiers |= ModControl; break;
                    case "alt": modifiers |= ModAlt; break;
                    case "shift": modifiers |= ModShift; break;
                    case "win":
                    case "windows": modifiers |= ModWin; break;
                    default:
                        error = "无法识别修饰键: " + parts[i];
                        return false;
                }
            }
            string name = parts[parts.Length - 1].Trim();
            key = VirtualKey(name);
            if (key == 0)
            {
                error = "无法识别按键: " + name;
                return false;
            }
            return true;
        }

        public static uint VirtualKey(string name)
        {
            if (name.Length == 1)
            {
                char c = char.ToUpperInvariant(name[0]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return c;
            }
            if (name.StartsWith("f", StringComparison.Ordinal) &&
                int.TryParse(name.Substring(1), out int f) && f >= 1 && f <= 24)
                return (uint)(0x70 + f - 1);

            switch (name)
            {
                case "space": return 0x20;
                case "tab":
                case "tap": return 0x09;
                case "win": return 0x5B;
                case "enter":
                case "return": return 0x0D;
                case "esc":
                case "escape": return 0x1B;
                case "backspace": return 0x08;
                case "delete":
                case "del": return 0x2E;
                case "insert":
                case "ins": return 0x2D;
                case "home": return 0x24;
                case "end": return 0x23;
                case "pageup":
                case "pgup": return 0x21;
                case "pagedown":
                case "pgdn": return 0x22;
                case "left": return 0x25;
                case "right": return 0x27;
                case "up": return 0x26;
                case "down": return 0x28;
                case "printscreen": return 0x2C;
                case "pause": return 0x13;
                case "minus": return 0xBD;
                case "plus": return 0xBB;
                case "comma": return 0xBC;
                case "period": return 0xBE;
                case "slash": return 0xBF;
                case "semicolon": return 0xBA;
                case "quote": return 0xDE;
                case "backtick": return 0xC0;
                case "leftbracket": return 0xDB;
                case "rightbracket": return 0xDD;
                default: return 0;
            }
        }

        public static string ToSendKeys(string combo)
        {
            uint mods, vk;
            string error;
            if (!TryParse(combo, out mods, out vk, out error)) throw new ArgumentException(error);
            string prefix = "";
            if ((mods & ModControl) != 0) prefix += "^";
            if ((mods & ModAlt) != 0) prefix += "%";
            if ((mods & ModShift) != 0) prefix += "+";
            string key = SendKeyName(vk);
            if ((mods & ModWin) != 0) throw new ArgumentException("Win 组合键请使用系统命令，或改用 ctrl/alt 组合");
            return prefix + key;
        }

        private static string SendKeyName(uint vk)
        {
            if (vk >= 'A' && vk <= 'Z') return "{" + ((char)vk).ToString().ToLowerInvariant() + "}";
            if (vk >= '0' && vk <= '9') return "{" + ((char)vk) + "}";
            if (vk >= 0x70 && vk <= 0x87) return "{F" + (vk - 0x70 + 1) + "}";
            switch (vk)
            {
                case 0x20: return " ";
                case 0x09: return "{TAB}";
                case 0x0D: return "{ENTER}";
                case 0x1B: return "{ESC}";
                case 0x08: return "{BACKSPACE}";
                case 0x2E: return "{DELETE}";
                case 0x2D: return "{INSERT}";
                case 0x24: return "{HOME}";
                case 0x23: return "{END}";
                case 0x21: return "{PGUP}";
                case 0x22: return "{PGDN}";
                case 0x25: return "{LEFT}";
                case 0x27: return "{RIGHT}";
                case 0x26: return "{UP}";
                case 0x28: return "{DOWN}";
                case 0x2C: return "{PRTSC}";
                case 0x13: return "{PAUSE}";
                default: throw new ArgumentException("该按键暂不支持 SendKeys");
            }
        }

        public static string Format(uint modifiers, uint key)
        {
            var parts = new List<string>();
            if ((modifiers & ModControl) != 0) parts.Add("ctrl");
            if ((modifiers & ModAlt) != 0) parts.Add("alt");
            if ((modifiers & ModShift) != 0) parts.Add("shift");
            if ((modifiers & ModWin) != 0) parts.Add("win");
            parts.Add(KeyName(key));
            return string.Join("+", parts.ToArray());
        }

        public static string KeyName(uint vk)
        {
            if (vk >= 'A' && vk <= 'Z') return ((char)vk).ToString().ToLowerInvariant();
            if (vk >= '0' && vk <= '9') return ((char)vk).ToString();
            if (vk >= 0x70 && vk <= 0x87) return "f" + (vk - 0x70 + 1);
            switch (vk)
            {
                case 0x20: return "space";
                case 0x09: return "tab";
                case 0x0D: return "enter";
                case 0x1B: return "esc";
                case 0x08: return "backspace";
                case 0x2E: return "delete";
                case 0x2D: return "insert";
                case 0x24: return "home";
                case 0x23: return "end";
                case 0x21: return "pageup";
                case 0x22: return "pagedown";
                case 0x25: return "left";
                case 0x27: return "right";
                case 0x26: return "up";
                case 0x28: return "down";
                case 0x2C: return "printscreen";
                case 0x13: return "pause";
                case 0xBD: return "minus";
                case 0xBB: return "plus";
                case 0xBC: return "comma";
                case 0xBE: return "period";
                case 0xBF: return "slash";
                case 0xBA: return "semicolon";
                case 0xDE: return "quote";
                case 0xC0: return "backtick";
                case 0xDB: return "leftbracket";
                case 0xDD: return "rightbracket";
                default: return "?";
            }
        }
    }

    internal static class ActionRunner
    {
        public static async Task RunAsync(IEnumerable<HotkeyAction> actions, ClipboardManager clipboard, AppSettings settings)
        {
            foreach (var action in actions ?? Enumerable.Empty<HotkeyAction>())
            {
                if (action == null || string.IsNullOrWhiteSpace(action.Type)) continue;
                string arg = action.Arg ?? "";
                switch (action.Type)
                {
                    case "key":
                        if (clipboard == null) throw new InvalidOperationException("剪贴板/按键服务尚未启动");
                        await clipboard.SendKeysAsync(arg).ConfigureAwait(false);
                        break;
                    case "open_url":
                        ActionExecutor.OpenUrl(arg);
                        break;
                    case "open_app":
                        ActionExecutor.OpenApp(ResolveApp(arg, settings));
                        break;
                    case "paste_text":
                        if (clipboard == null) throw new InvalidOperationException("剪贴板服务尚未启动");
                        await clipboard.SetTextAsync(arg).ConfigureAwait(false);
                        break;
                    case "system":
                        ExecuteSystem(arg);
                        break;
                    case "window":
                        ExecuteWindow(arg);
                        break;
                    case "delay":
                        int ms;
                        if (int.TryParse(arg, out ms) && ms > 0 && ms <= 60000)
                            await Task.Delay(ms).ConfigureAwait(false);
                        break;
                    default:
                        throw new InvalidOperationException("未知动作: " + action.Type);
                }
            }
        }

        public static string ResolveApp(string arg, AppSettings settings)
        {
            if (string.IsNullOrWhiteSpace(arg)) throw new ArgumentException("应用标签/路径为空");
            var app = settings.Apps.FirstOrDefault(a =>
                string.Equals(a.Id, arg, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.Label, arg, StringComparison.OrdinalIgnoreCase));
            return app == null ? arg : app.Target;
        }

        public static void ExecuteSystem(string command)
        {
            switch ((command ?? "").Trim().ToLowerInvariant())
            {
                case "lock": NativeMethods.LockWorkStation(); break;
                case "sleep": NativeMethods.SetSuspendState(false, false, false); break;
                case "show_desktop": NativeMethods.WinD(); break;
                case "minimize_all": NativeMethods.WinD(); break;
                case "mute": NativeMethods.KeyPress(0xAD); break;
                case "volume_up": NativeMethods.KeyPress(0xAF); break;
                case "volume_down": NativeMethods.KeyPress(0xAE); break;
                case "close_window": NativeMethods.CloseForegroundWindow(); break;
                case "task_manager": NativeMethods.CtrlShiftEsc(); break;
                default:
                    RunShellCommand(command);
                    break;
            }
        }

        private static void RunShellCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                throw new ArgumentException("系统命令为空");

            if (command.IndexOf('\n') >= 0)
            {
                string script = Path.Combine(Path.GetTempPath(),
                    "keydeck_cmd_" + Guid.NewGuid().ToString("N") + ".cmd");
                File.WriteAllText(script, "@echo off\r\n" + command.Replace("\r\n", "\n").Replace("\n", "\r\n"));
                var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c \"" + script + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                if (process != null)
                {
                    Task.Run(() =>
                    {
                        try { process.WaitForExit(); } catch { }
                        try { File.Delete(script); } catch { }
                    });
                }
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + command,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }

        public static void ExecuteWindow(string command)
        {
            IntPtr hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) throw new InvalidOperationException("没有前台窗口");
            switch ((command ?? "").Trim().ToLowerInvariant())
            {
                case "maximize": NativeMethods.ShowWindow(hwnd, 3); break;
                case "minimize": NativeMethods.ShowWindow(hwnd, 6); break;
                case "left": NativeMethods.SnapWindow(hwnd, false); break;
                case "right": NativeMethods.SnapWindow(hwnd, true); break;
                case "center": NativeMethods.CenterWindow(hwnd); break;
                case "next_monitor": NativeMethods.MoveToNextMonitor(hwnd); break;
                default:
                    string raw = (command ?? "").Trim();
                    string key = raw.ToLowerInvariant().Replace(" ", "");
                    if (key == "win+left" || key == "left") { NativeMethods.SnapWindow(hwnd, false); break; }
                    if (key == "win+right" || key == "right") { NativeMethods.SnapWindow(hwnd, true); break; }
                    if (key == "win+up" || key == "maximize") { NativeMethods.ShowWindow(hwnd, 3); break; }
                    if (key == "win+down" || key == "minimize") { NativeMethods.ShowWindow(hwnd, 6); break; }
                    if (key == "win+center" || key == "center") { NativeMethods.CenterWindow(hwnd); break; }
                    if (key == "win+next_monitor" || key == "next_monitor") { NativeMethods.MoveToNextMonitor(hwnd); break; }
                    string[] parts = raw.Split(',');
                    int x, y, w, h;
                    if (parts.Length == 4 &&
                        int.TryParse(parts[0].Trim(), out x) &&
                        int.TryParse(parts[1].Trim(), out y) &&
                        int.TryParse(parts[2].Trim(), out w) &&
                        int.TryParse(parts[3].Trim(), out h) &&
                        w > 100 && h > 100)
                    {
                        NativeMethods.SetWindowRect(hwnd, x, y, w, h);
                        break;
                    }
                    throw new ArgumentException("未知窗口命令，可用：left/right/maximize/minimize/center/next_monitor、win+left 等，或 x,y,w,h");
            }
        }
    }

    internal static class NativeMethods
    {
        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        public static extern bool LockWorkStation();

        [DllImport("powrprof.dll", SetLastError = true)]
        public static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private const uint KeyUp = 0x0002;

        public static void KeyPress(byte vk)
        {
            keybd_event(vk, 0, 0, UIntPtr.Zero);
            keybd_event(vk, 0, KeyUp, UIntPtr.Zero);
        }

        public static void SendCombo(string combo)
        {
            uint mods, key;
            string error;
            if (!HotkeyParser.TryParse(combo, out mods, out key, out error))
                throw new ArgumentException(error);
            var pressed = new System.Collections.Generic.List<byte>();
            if ((mods & HotkeyParser.ModControl) != 0) { keybd_event(0x11, 0, 0, UIntPtr.Zero); pressed.Add(0x11); }
            if ((mods & HotkeyParser.ModAlt) != 0) { keybd_event(0x12, 0, 0, UIntPtr.Zero); pressed.Add(0x12); }
            if ((mods & HotkeyParser.ModShift) != 0) { keybd_event(0x10, 0, 0, UIntPtr.Zero); pressed.Add(0x10); }
            if ((mods & HotkeyParser.ModWin) != 0) { keybd_event(0x5B, 0, 0, UIntPtr.Zero); pressed.Add(0x5B); }
            keybd_event((byte)key, 0, 0, UIntPtr.Zero);
            keybd_event((byte)key, 0, KeyUp, UIntPtr.Zero);
            for (int i = pressed.Count - 1; i >= 0; i--)
                keybd_event(pressed[i], 0, KeyUp, UIntPtr.Zero);
        }

        public static void WinD()
        {
            keybd_event(0x5B, 0, 0, UIntPtr.Zero);
            keybd_event((byte)'D', 0, 0, UIntPtr.Zero);
            keybd_event((byte)'D', 0, KeyUp, UIntPtr.Zero);
            keybd_event(0x5B, 0, KeyUp, UIntPtr.Zero);
        }

        public static void CtrlShiftEsc()
        {
            keybd_event(0x11, 0, 0, UIntPtr.Zero);
            keybd_event(0x10, 0, 0, UIntPtr.Zero);
            keybd_event(0x1B, 0, 0, UIntPtr.Zero);
            keybd_event(0x1B, 0, KeyUp, UIntPtr.Zero);
            keybd_event(0x10, 0, KeyUp, UIntPtr.Zero);
            keybd_event(0x11, 0, KeyUp, UIntPtr.Zero);
        }

        public static void CloseForegroundWindow()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd != IntPtr.Zero) PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }

        public static void SnapWindow(IntPtr hwnd, bool right)
        {
            Rectangle area = Screen.FromHandle(hwnd).WorkingArea;
            int half = area.Width / 2;
            SetWindowPos(hwnd, IntPtr.Zero, right ? area.Left + half : area.Left, area.Top,
                half, area.Height, 0x0040);
        }

        public static void SetWindowRect(IntPtr hwnd, int x, int y, int width, int height)
        {
            SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, 0x0040);
        }

        public static void CenterWindow(IntPtr hwnd)        {
            RECT rect;
            if (!GetWindowRect(hwnd, out rect)) return;
            Rectangle area = Screen.FromHandle(hwnd).WorkingArea;
            int width = Math.Max(400, rect.Right - rect.Left);
            int height = Math.Max(300, rect.Bottom - rect.Top);
            int x = area.Left + (area.Width - width) / 2;
            int y = area.Top + (area.Height - height) / 2;
            SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, 0x0040);
        }

        public static void MoveToNextMonitor(IntPtr hwnd)
        {
            Screen current = Screen.FromHandle(hwnd);
            var screens = Screen.AllScreens;
            if (screens.Length < 2) return;
            int index = Array.IndexOf(screens, current);
            Screen next = screens[(index + 1) % screens.Length];
            Rectangle target = next.WorkingArea;
            SetWindowPos(hwnd, IntPtr.Zero, target.Left + 40, target.Top + 40,
                Math.Min(1000, target.Width - 80), Math.Min(700, target.Height - 80), 0x0040);
        }
    }
}
