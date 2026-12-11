using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using DeskLink.Core;

namespace DeskLink
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                System.IO.Directory.CreateDirectory(AppPaths.DataDir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(AppPaths.DataDir, "bootstrap.log"),
                    DateTime.Now.ToString("O") + " args=" + string.Join(" ", args) + Environment.NewLine);
            }
            catch { }
            if (args.Any(a => string.Equals(a, "--headless", StringComparison.OrdinalIgnoreCase)))
            {
                RunHeadless(args);
                return;
            }

            if (args.Any(a => string.Equals(a, "--ui-selftest", StringComparison.OrdinalIgnoreCase)))
            {
                RunUiSelfTest();
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            try
            {
                bool created;
                using (var mutex = new Mutex(true, "DeskLink.SingleInstance.v1", out created))
                {
                    if (!created)
                    {
                        ActivateExistingInstance();
                        return;
                    }

                    using (var activate = new EventWaitHandle(false, EventResetMode.AutoReset, "DeskLink.Activate.v1"))
                    {
                        Application.ThreadException += (s, e) => Crash("ThreadException", e.Exception);
                        AppDomain.CurrentDomain.UnhandledException += (s, e) => Crash("UnhandledException", e.ExceptionObject as Exception);

                        var settings = AppSettings.Load();
                        bool startMinimized = args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

                        using (var controller = new AppController(settings))
                        {
                            var form = new MainForm(controller, startMinimized);
                            var activateThread = new Thread(() =>
                            {
                                try
                                {
                                    while (!form.IsDisposed)
                                    {
                                        if (!activate.WaitOne(1000)) continue;
                                        try
                                        {
                                            Log.Info("收到第二实例激活请求，显示窗口");
                                            form.BeginInvoke(new Action(form.ShowFromTray));
                                        }
                                        catch { }
                                    }
                                }
                                catch { }
                            });
                            activateThread.IsBackground = true;
                            activateThread.Name = "DeskLink Activate";
                            activateThread.Start();
                            Application.Run(form);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Crash("Main", ex);
                MessageBox.Show("KeyDeck 启动失败：\n" + ex.Message, "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void RunHeadless(string[] args)
        {
            var settings = AppSettings.Load();
            int port;
            if (TryArg(args, "--port", out port) && port > 0) settings.Port = port;
            string receive;
            if (TryArg(args, "--receive", out receive) && !string.IsNullOrWhiteSpace(receive)) settings.ReceiveFolder = receive;
            if (args.Any(a => string.Equals(a, "--no-pairing", StringComparison.OrdinalIgnoreCase))) settings.RequirePairing = false;
            string code;
            if (TryArg(args, "--code", out code) && code.Length == 6) settings.PairCode = code;
            settings.Save();

            int seconds = 0;
            TryArg(args, "--seconds", out seconds);

            using (var controller = new AppController(settings))
            {
                controller.LogReceived += line => Console.WriteLine(line);
                controller.TransferChanged += info =>
                    Console.WriteLine("TRANSFER " + info.FileName + " " + info.Transferred + "/" + info.Total + (info.Done ? " DONE" : "") + (info.Failed ? " FAILED" : ""));
                controller.FileReceived += (path, peer) => Console.WriteLine("FILE_RECEIVED " + path);
                try
                {
                    controller.Start();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("START_FAILED " + ex.Message);
                    Environment.ExitCode = 2;
                    return;
                }

                if (controller.Server == null)
                {
                    Console.WriteLine("START_FAILED 服务未启动（端口被占用，或设置里关闭了互联页）");
                    Environment.ExitCode = 2;
                    return;
                }

                Console.WriteLine("READY port=" + settings.Port + " code=" + settings.PairCode + " pairing=" + settings.RequirePairing);
                foreach (var ip in LinkServer.LocalIPv4Addresses()) Console.WriteLine("IP " + ip);

                string sendFile;
                if (TryArg(args, "--send-file", out sendFile) && System.IO.File.Exists(sendFile))
                {
                    var ignored = System.Threading.Tasks.Task.Run(async () =>
                    {
                        for (int i = 0; i < 40; i++)
                        {
                            if (controller.Server != null && controller.Server.PrimaryPeer != null)
                            {
                                try
                                {
                                    await System.Threading.Tasks.Task.Delay(700).ConfigureAwait(false);
                                    await controller.Server.SendFileToPrimaryAsync(sendFile).ConfigureAwait(false);
                                    Console.WriteLine("SEND_FILE_DONE " + sendFile);
                                }
                                catch (Exception ex) { Console.WriteLine("SEND_FILE_FAILED " + ex.Message); }
                                return;
                            }
                            await System.Threading.Tasks.Task.Delay(250).ConfigureAwait(false);
                        }
                    });
                }

                var stop = new ManualResetEventSlim(false);
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; stop.Set(); };
                if (seconds > 0) stop.Wait(TimeSpan.FromSeconds(seconds));
                else stop.Wait();
                controller.Stop();
            }
        }

        private static void RunUiSelfTest()
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var settings = AppSettings.Load();
                if (Environment.GetEnvironmentVariable("KEYDECK_UI_SAMPLE") == "1")
                {
                    settings.Apps.Add(new DeskLink.Core.AppEntry { Label = "记事本", Target = @"C:\Windows\notepad.exe" });
                    settings.Hotkeys.Add(new DeskLink.Core.HotkeyBinding
                    {
                        Id = "h1", Label = "打开记事本", Combo = "ctrl+alt+1", Enabled = true,
                        Actions = new List<DeskLink.Core.HotkeyAction> { new DeskLink.Core.HotkeyAction("open_app", @"C:\Windows\notepad.exe") }
                    });
                    settings.Hotkeys.Add(new DeskLink.Core.HotkeyBinding
                    {
                        Id = "h2", Label = "复制并搜索", Combo = "ctrl+alt+2", Enabled = true,
                        Actions = new List<DeskLink.Core.HotkeyAction>
                        {
                            new DeskLink.Core.HotkeyAction("key", "ctrl+c"),
                            new DeskLink.Core.HotkeyAction("open_url", "https://www.baidu.com")
                        }
                    });
                    settings.Hotkeys.Add(new DeskLink.Core.HotkeyBinding
                    {
                        Id = "h3", Label = "切换“打开记事本”", Combo = "ctrl+alt+3", Enabled = false,
                        Actions = new List<DeskLink.Core.HotkeyAction> { new DeskLink.Core.HotkeyAction("toggle_hotkey", "h1") }
                    });
                }
                settings.StartMinimized = false;
                settings.LastSeenVersion = Protocol.Version;
                using (var controller = new AppController(settings))
                {
                    UiLog("creating form");
                    var form = new MainForm(controller);
                    UiLog("form created");
                    form.Show();
                    Application.DoEvents();
                    UiLog("form shown");
                    if (Environment.GetEnvironmentVariable("KEYDECK_UI_TALL") == "1")
                        form.Size = new System.Drawing.Size(1040, 1280);
                    System.IO.Directory.CreateDirectory(AppPaths.DataDir);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(AppPaths.DataDir, "ui-shown.txt"), DateTime.Now.ToString("O"));
                    for (int page = 0; page < 4; page++)
                    {
                        form.SelectPageForTest(page);
                        form.Refresh();
                        Application.DoEvents();
                        using (var bitmap = new System.Drawing.Bitmap(form.Width, form.Height))
                        {
                            form.DrawToBitmap(bitmap, new System.Drawing.Rectangle(0, 0, form.Width, form.Height));
                            bitmap.Save(System.IO.Path.Combine(AppPaths.DataDir, "ui-page" + page + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    form.Close();

                    var sample = new DeskLink.Core.HotkeyBinding
                    {
                        Label = "示例快捷键",
                        Combo = "ctrl+alt+1",
                        Enabled = true,
                        Actions = new List<DeskLink.Core.HotkeyAction>
                        {
                            new DeskLink.Core.HotkeyAction("key", "ctrl+c"),
                            new DeskLink.Core.HotkeyAction("system", "lock"),
                            new DeskLink.Core.HotkeyAction("window", "left"),
                            new DeskLink.Core.HotkeyAction("open_url", "https://www.baidu.com")
                        }
                    };
                    using (var dialog = new HotkeyDialog(sample))
                    {
                        dialog.Show();
                        Application.DoEvents();
                        using (var bitmap = new System.Drawing.Bitmap(dialog.Width, dialog.Height))
                        {
                            dialog.DrawToBitmap(bitmap, new System.Drawing.Rectangle(0, 0, dialog.Width, dialog.Height));
                            bitmap.Save(System.IO.Path.Combine(AppPaths.DataDir, "hotkey-dialog.png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                        dialog.Close();
                    }
                    UiLog("closed");
                }
            }
            catch (Exception ex)
            {
                Crash("UiSelfTest", ex);
            }
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        private static void ActivateExistingInstance()
        {
            try
            {
                using (var activate = EventWaitHandle.OpenExisting("DeskLink.Activate.v1"))
                {
                    activate.Set();
                    return;
                }
            }
            catch { }

            // Fallback for an older build that has no activate event: find its hidden form.
            uint current = (uint)Process.GetCurrentProcess().Id;
            IntPtr found = IntPtr.Zero;
            EnumWindows((hWnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == current) return true;
                try
                {
                    var process = Process.GetProcessById((int)pid);
                    if (!string.Equals(process.ProcessName, "KeyDeck", StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch { return true; }
                found = hWnd;
                return false;
            }, IntPtr.Zero);

            if (found != IntPtr.Zero)
            {
                ShowWindow(found, 5);
                SetForegroundWindow(found);
            }
            else
            {
                MessageBox.Show("KeyDeck 已经在运行，但窗口隐藏在托盘或后台。请到任务管理器结束 KeyDeck 后重新启动。",
                    "KeyDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private static void UiLog(string message)
        {
            try
            {
                System.IO.Directory.CreateDirectory(AppPaths.DataDir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(AppPaths.DataDir, "ui-debug.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        private static void Crash(string source, Exception ex)
        {
            try
            {
                string text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + source + "] " + ex + Environment.NewLine;
                string path = System.IO.Path.Combine(AppPaths.DataDir, "crash.log");
                System.IO.Directory.CreateDirectory(AppPaths.DataDir);
                System.IO.File.AppendAllText(path, text);
                Log.Error(text);
            }
            catch { }
        }

        private static bool TryArg(string[] args, string name, out int value)
        {
            value = 0;
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return int.TryParse(args[i + 1], out value);
            return false;
        }

        private static bool TryArg(string[] args, string name, out string value)
        {
            value = null;
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    value = args[i + 1];
                    return true;
                }
            return false;
        }
    }
}
