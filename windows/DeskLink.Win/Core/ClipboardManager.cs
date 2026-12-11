using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DeskLink.Core
{
    /// <summary>
    /// All clipboard and SendKeys access happens on one dedicated STA thread.
    /// </summary>
    internal sealed class ClipboardManager : IDisposable
    {
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
        private readonly object _gate = new object();
        private SynchronizationContext _context;
        private Thread _thread;
        private string _lastValue;
        private bool _disposed;

        public event Action<string> LocalClipboardChanged;

        public ClipboardManager()
        {
            _thread = new Thread(RunThread);
            _thread.IsBackground = true;
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Name = "DeskLink Clipboard STA";
            _thread.Start();
            if (!_ready.Wait(4000)) throw new InvalidOperationException("剪贴板线程启动失败");
        }

        private void RunThread()
        {
            try
            {
                var context = new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(context);
                _context = context;

                // Automatic clipboard sync is disabled by design (text transfer is
                // manual), so there is no background polling: polling could block
                // the STA thread while the clipboard is owned by a hung process.
                _ready.Set();
                Application.Run();
            }
            catch (Exception ex)
            {
                Log.Error("剪贴板线程异常: " + ex.Message);
                _ready.Set();
            }
        }

        private void PollClipboard()
        {
            if (_disposed) return;
            try
            {
                if (!Clipboard.ContainsText()) return;
                string text = Clipboard.GetText();
                if (text == null) return;
                if (text == _lastValue) return;
                _lastValue = text;
                var handler = LocalClipboardChanged;
                if (handler != null) handler(text);
            }
            catch
            {
                // Clipboard can be locked by another process. Try again next tick.
            }
        }

        public Task<string> GetTextAsync()
        {
            return Task.Run(() => Dispatch(ReadText));
        }

        public Task SetTextAsync(string text)
        {
            return Task.Run(() => Dispatch(() =>
            {
                WriteText(text);
                return true;
            }));
        }

        public Task<bool> CopySelectionAsync()
        {
            return Task.Run(() => Dispatch(() =>
            {
                try
                {
                    SendKeys.SendWait("^c");
                    Thread.Sleep(220);
                    string selected = ReadText();
                    if (!string.IsNullOrEmpty(selected)) _lastValue = selected;
                    return !string.IsNullOrEmpty(selected);
                }
                catch (Exception ex)
                {
                    Log.Warn("读取选中内容失败: " + ex.Message);
                    return false;
                }
            }));
        }

        public Task PasteTextAsync(string text)
        {
            return Task.Run(() => Dispatch(() =>
            {
                WriteText(text);
                Thread.Sleep(120);
                try
                {
                    SendKeys.SendWait("^v");
                }
                catch
                {
                    NativeMethods.SendCombo("ctrl+v");
                }
                return true;
            }));
        }

        public Task SendKeysAsync(string combo)
        {
            return Task.Run(() => Dispatch(() =>
            {
                if ((combo ?? "").IndexOf("win", StringComparison.OrdinalIgnoreCase) >= 0)
                    NativeMethods.SendCombo(combo);
                else
                    SendKeys.SendWait(HotkeyParser.ToSendKeys(combo));
                return true;
            }));
        }

        public Task SendRawKeysAsync(string sendKeys)
        {
            return Task.Run(() => Dispatch(() =>
            {
                SendKeys.SendWait(sendKeys);
                return true;
            }));
        }

        private string ReadText()
        {
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    if (!Clipboard.ContainsText()) return string.Empty;
                    return Clipboard.GetText() ?? string.Empty;
                }
                catch (Exception)
                {
                    Thread.Sleep(45);
                }
            }
            return string.Empty;
        }

        private void WriteText(string text)
        {
            if (text == null) text = string.Empty;
            Exception last = null;
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    Clipboard.SetDataObject(text, true, 10, 100);
                    _lastValue = text;
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    Thread.Sleep(45);
                }
            }
            if (last != null) throw last;
        }

        private T Dispatch<T>(Func<T> func)
        {
            if (_disposed) throw new ObjectDisposedException("ClipboardManager");
            var context = _context;
            if (context == null) throw new InvalidOperationException("剪贴板线程未就绪");
            var tcs = new TaskCompletionSource<T>();
            context.Post(_ =>
            {
                try { tcs.TrySetResult(func()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }, null);
            if (!tcs.Task.Wait(8000))
                throw new TimeoutException("剪贴板操作超时");
            return tcs.Task.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                var context = _context;
                if (context != null)
                    context.Post(_ =>
                    {
                        Application.ExitThread();
                    }, null);
                _thread.Join(1500);
            }
            catch { }
        }
    }

    internal static class ActionExecutor
    {
        public static void OpenUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("网址为空");
            url = url.Trim();
            if (!url.Contains("://")) url = "https://" + url;
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                throw new ArgumentException("网址格式不正确: " + url);
            if (uri.Scheme != "http" && uri.Scheme != "https")
                throw new ArgumentException("只允许 http/https 网址");
            RunOnSta(() =>
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)
                {
                    UseShellExecute = true
                });
            });
        }

        public static void OpenApp(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException("应用/路径为空");
            target = target.Trim();
            if (target.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                throw new ArgumentException("应用/路径包含非法字符");
            RunOnSta(() =>
            {
                var info = new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true };
                try
                {
                    if (System.IO.File.Exists(target))
                        info.WorkingDirectory = System.IO.Path.GetDirectoryName(target);
                }
                catch { }
                System.Diagnostics.Process.Start(info);
            });
        }

        // ShellExecute is most reliable on an STA thread with a normal desktop context.
        private static void RunOnSta(Action action)
        {
            Exception error = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { error = ex; }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            if (!thread.Join(5000)) throw new InvalidOperationException("启动进程超时");
            if (error != null) throw new InvalidOperationException(error.Message, error);
        }
    }
}
