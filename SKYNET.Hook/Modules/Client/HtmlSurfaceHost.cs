using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
namespace SKYNET.Hook;

/// <summary>
/// The browser behind ISteamHTMLSurface (a helper of <see cref="SteamHTMLSurface"/>, not an interface of its own). Port of the legacy HtmlSurfaceHost
/// (tag legacy-steam-api): one STA thread runs a hidden borderless WinForms form (640x480 off screen) that holds one WebBrowser control (MSHTML) per
/// browser handle; a 66 ms timer paints each browser into a BGRA buffer and posts HTML_NeedsPaint_t. Every call from the game is marshalled onto that
/// thread. Callbacks posted (id: struct size): 4501 BrowserReady 4 (as the result of CreateBrowser), 4502 NeedsPaint 56, 4503 StartRequest 40,
/// 4504 CloseBrowser 4, 4505 URLChanged 48, 4506 FinishedRequest 24, 4507 OpenLinkInNewTab 16, 4508 ChangedTitle 16, 4509 SearchResults 12,
/// 4510 CanGoBackAndForward 8, 4513 LinkAtPosition 32, 4514 JSAlert 16, 4515 JSConfirm 16, 4516 FileOpenDialog 24 (x64 layouts). The scroll callbacks
/// (4511, 4512) are not posted. The const char* members of these structures point into a ring of native strings that stays valid long enough for the
/// game's next RunCallbacks.
/// </summary>
internal sealed class HtmlSurfaceHost : IDisposable
{
    private const int DefaultWidth = 640, DefaultHeight = 480, MaxDimension = 8192, PaintIntervalMs = 66;
    private const int WMKeyDown = 0x0100, WMKeyUp = 0x0101, WMChar = 0x0102, WMMouseMove = 0x0200, WMMouseWheel = 0x020A;
    private const int MKLButton = 0x0001, MKRButton = 0x0002, MKMButton = 0x0010;

    private readonly ConcurrentDictionary<uint, PendingJsDialog> pendingJsDialogs = new ConcurrentDictionary<uint, PendingJsDialog>();
    private readonly ConcurrentDictionary<uint, PendingFileDialog> pendingFileDialogs = new ConcurrentDictionary<uint, PendingFileDialog>();
    private readonly ManualResetEventSlim ready = new ManualResetEventSlim(false);
    private readonly Dictionary<uint, BrowserSession> browsers = new Dictionary<uint, BrowserSession>();   // UI thread only
    private readonly object lifecycleGate = new object();

    private Thread? thread;
    private HostForm? form;
    private System.Windows.Forms.Timer? paintTimer;
    private int nextBrowserHandle;
    private bool disposed;
    private Exception? startupFailure;

    // ---- native strings for the callback structures ----

    private static readonly IntPtr[] Ring = new IntPtr[256];
    private static int _ringAt;

    private static long Str(string? s)
    {
        var b = Encoding.UTF8.GetBytes(s ?? "");
        var p = Marshal.AllocHGlobal(b.Length + 1);
        Marshal.Copy(b, 0, p, b.Length); Marshal.WriteByte(p, b.Length, 0);
        lock (Ring) { var i = _ringAt++ % Ring.Length; if (Ring[i] != IntPtr.Zero) Marshal.FreeHGlobal(Ring[i]); Ring[i] = p; }
        return (long)p;
    }

    private static void Ptr(byte[] b, int at, long p) => N.W64(b, at, (ulong)p);
    private static void Post(int id, byte[] data) => Hub.Post(id, data);
    private static byte[] Handle4(uint h) => N.Struct(4, b => N.W32(b, 0, (int)h));
    private static byte[] HandleStr(uint h, int size, string s) => N.Struct(size, b => { N.W32(b, 0, (int)h); Ptr(b, 8, Str(s)); });

    // ---- lifecycle ----

    public bool Start()
    {
        lock (lifecycleGate)
        {
            if (disposed) return false;
            if (thread != null) return startupFailure == null;
            thread = new Thread(ThreadMain) { IsBackground = true, Name = "SKYNET HTML Surface" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        ready.Wait(TimeSpan.FromSeconds(2));
        return ready.IsSet && startupFailure == null;
    }

    public ulong CreateBrowser(string userAgent, string userCss)
    {
        var call = Hub.NewCall();
        if (!Start()) { Hub.CompleteCall(call, 4501, new byte[4]); return call; }
        Run(() =>
        {
            try
            {
                var handle = unchecked((uint)Interlocked.Increment(ref nextBrowserHandle));
                if (handle == 0) handle = unchecked((uint)Interlocked.Increment(ref nextBrowserHandle));
                var browser = new SurfaceWebBrowser((message, confirm) => ShowJavaScriptDialog(handle, message, confirm))
                {
                    ScriptErrorsSuppressed = true, ScrollBarsEnabled = true, IsWebBrowserContextMenuEnabled = false, WebBrowserShortcutsEnabled = false,
                    AllowWebBrowserDrop = false, Size = new Size(DefaultWidth, DefaultHeight), Location = Point.Empty,
                };
                browser.CreateControl();
                var session = new BrowserSession(handle, browser, userAgent, userCss);
                browsers[handle] = session;
                form!.Controls.Add(browser);
                browser.BringToFront();
                HookBrowserEvents(session);
                Hub.CompleteCall(call, 4501, Handle4(handle));
            }
            catch (Exception ex) { Log.W("HTML browser creation failed: " + ex.Message); Hub.CompleteCall(call, 4501, new byte[4]); }
        });
        return call;
    }

    public void RemoveBrowser(uint handle)
    {
        CancelPendingDialog(handle);
        Run(() =>
        {
            if (!browsers.TryGetValue(handle, out var s)) return;
            browsers.Remove(handle);
            form!.Controls.Remove(s.Browser);
            s.Browser.Dispose();
            s.ReleasePixelBufferDeferred();
            Post(4504, Handle4(handle));
        });
    }

    public void JavaScriptDialogResponse(uint handle, bool result) { if (pendingJsDialogs.TryGetValue(handle, out var d)) d.TrySetResult(result); }

    public void FileDialogResponse(uint handle, IReadOnlyList<string> selected)
    {
        var files = selected.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => { try { return Path.GetFullPath(p); } catch { return ""; } })
            .Where(p => p.Length > 0 && File.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(256).ToArray();
        if (pendingFileDialogs.TryGetValue(handle, out var d)) d.TrySetResult(files);
    }

    public void Dispose()
    {
        HostForm? f; Thread? t;
        lock (lifecycleGate) { if (disposed) return; disposed = true; f = form; t = thread; }
        foreach (var h in pendingJsDialogs.Keys.Concat(pendingFileDialogs.Keys).Distinct()) CancelPendingDialog(h);
        if (f != null && !f.IsDisposed) { try { f.BeginInvoke(new Action(f.Close)); } catch (InvalidOperationException) { } }
        if (t != null && t.IsAlive && t != Thread.CurrentThread) t.Join(TimeSpan.FromSeconds(2));
        ready.Dispose();
    }

    // ---- calls from the game ----

    public void LoadUrl(uint handle, string url, string postData)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        With(handle, s => RequestNavigation(s, uri.AbsoluteUri, postData, false));
    }

    public void AllowStartRequest(uint handle, bool allowed) => With(handle, s =>
    {
        var nav = s.PendingNavigation;
        if (nav == null) return;
        s.PendingNavigation = null;
        if (!allowed) return;
        s.AllowNextNavigation = true;
        var headers = string.Join("\r\n", s.Headers.Select(p => p.Key + ": " + p.Value));
        s.Browser.Navigate(nav.Url, null, string.IsNullOrEmpty(nav.PostData) ? null : Encoding.UTF8.GetBytes(nav.PostData), headers);
    });

    public void AddHeader(uint handle, string key, string value) { if (!string.IsNullOrWhiteSpace(key)) With(handle, s => s.Headers[key.Trim()] = value ?? ""); }

    public void SetSize(uint handle, uint width, uint height)
    {
        var w = (int)Math.Max(1, Math.Min(MaxDimension, width)); var h = (int)Math.Max(1, Math.Min(MaxDimension, height));
        With(handle, s => { s.Browser.Size = new Size(w, h); s.Dirty = true; });
    }

    public void SetDpiScaling(uint handle, float scale) => With(handle, s => { s.DpiScale = ClampScale(scale); ApplyZoom(s); });
    public void SetPageScale(uint handle, float scale) => With(handle, s => { s.PageScale = ClampScale(scale); ApplyZoom(s); });
    public void SetBackgroundMode(uint handle, bool background) => With(handle, s => s.Background = background);
    public void ExecuteJavaScript(uint handle, string script) => With(handle, s => { if (s.Browser.Document != null) { ExecuteScript(s, script); s.Dirty = true; } });
    public void Reload(uint handle) => With(handle, s => s.Browser.Refresh(WebBrowserRefreshOption.Completely));
    public void StopLoad(uint handle) => With(handle, s => s.Browser.Stop());
    public void GoBack(uint handle) => With(handle, s => { if (s.Browser.CanGoBack) s.Browser.GoBack(); });
    public void GoForward(uint handle) => With(handle, s => { if (s.Browser.CanGoForward) s.Browser.GoForward(); });

    public void SetHorizontalScroll(uint handle, uint pos) => With(handle, s =>
    {
        var w = s.Browser.Document?.Window;
        if (w != null) { w.ScrollTo((int)Math.Min(int.MaxValue, pos), w.Position.Y); s.Dirty = true; }
    });

    public void SetVerticalScroll(uint handle, uint pos) => With(handle, s =>
    {
        var w = s.Browser.Document?.Window;
        if (w != null) { w.ScrollTo(w.Position.X, (int)Math.Min(int.MaxValue, pos)); s.Dirty = true; }
    });

    public void SetKeyFocus(uint handle, bool focused) => With(handle, s => { if (focused) s.Browser.Focus(); else form!.Focus(); });

    public void SendKey(uint handle, int message, uint keyCode) => With(handle, s => SendMessage(s.Browser.Handle, message, new IntPtr(keyCode), IntPtr.Zero));
    public void KeyDown(uint handle, uint code) => SendKey(handle, WMKeyDown, code);
    public void KeyUp(uint handle, uint code) => SendKey(handle, WMKeyUp, code);
    public void KeyChar(uint handle, uint ch) => SendKey(handle, WMChar, ch);

    public void SendMouseMove(uint handle, int x, int y) => With(handle, s =>
    {
        s.MouseX = x; s.MouseY = y;
        SendMessage(s.Browser.Handle, WMMouseMove, IntPtr.Zero, MakeLParam(x, y));
    });

    public void SendMouseButton(uint handle, int button, bool down, bool doubleClick) => With(handle, s =>
    {
        var state = button == 0 ? MKLButton : button == 1 ? MKRButton : MKMButton;
        SendMessage(s.Browser.Handle, MouseMessage(button, down, doubleClick), down ? new IntPtr(state) : IntPtr.Zero, MakeLParam(s.MouseX, s.MouseY));
    });

    public void SendMouseWheel(uint handle, int delta) => With(handle, s => SendMessage(s.Browser.Handle, WMMouseWheel, new IntPtr(unchecked(delta << 16)), MakeLParam(s.MouseX, s.MouseY)));

    public void CopyToClipboard(uint handle) => With(handle, s => s.Browser.Document?.ExecCommand("Copy", false, null));
    public void PasteFromClipboard(uint handle) => With(handle, s => s.Browser.Document?.ExecCommand("Paste", false, null));

    public void Find(uint handle, string search, bool reverse) => With(handle, s =>
    {
        var found = s.Browser.Document?.Body != null && !string.IsNullOrEmpty(search);
        if (found) ExecuteScript(s, "window.find('" + JavaScriptString(search) + "',false," + (reverse ? "true" : "false") + ",true,false,true,false);");
        Post(4509, N.Struct(12, b => { N.W32(b, 0, (int)handle); N.W32(b, 4, found ? 1 : 0); N.W32(b, 8, found ? 1 : 0); }));
    });

    public void GetLinkAtPosition(uint handle, int x, int y) => With(handle, s =>
    {
        var href = s.Browser.Document?.GetElementFromPoint(new Point(x, y))?.GetAttribute("href") ?? "";
        Post(4513, N.Struct(32, b => { N.W32(b, 0, (int)handle); N.W32(b, 4, Math.Max(0, x)); N.W32(b, 8, Math.Max(0, y)); Ptr(b, 16, Str(href)); }));
    });

    // ---- dialogs ----

    private bool ShowJavaScriptDialog(uint handle, string message, bool confirm)
    {
        var dialog = new PendingJsDialog();
        if (!pendingJsDialogs.TryAdd(handle, dialog)) return false;
        try
        {
            Post(confirm ? 4515 : 4514, HandleStr(handle, 16, message));
            return dialog.Wait(TimeSpan.FromMinutes(5));
        }
        finally
        {
            if (pendingJsDialogs.TryGetValue(handle, out var cur) && ReferenceEquals(cur, dialog)) pendingJsDialogs.TryRemove(handle, out _);
            dialog.Dispose();
        }
    }

    private string[] ShowFileDialog(uint handle, string title, string initialFile)
    {
        var dialog = new PendingFileDialog();
        if (!pendingFileDialogs.TryAdd(handle, dialog)) return new string[0];
        try
        {
            Post(4516, N.Struct(24, b => { N.W32(b, 0, (int)handle); Ptr(b, 8, Str(title)); Ptr(b, 16, Str(initialFile)); }));
            return dialog.Wait(TimeSpan.FromMinutes(5));
        }
        finally
        {
            if (pendingFileDialogs.TryGetValue(handle, out var cur) && ReferenceEquals(cur, dialog)) pendingFileDialogs.TryRemove(handle, out _);
            dialog.Dispose();
        }
    }

    private void CancelPendingDialog(uint handle)
    {
        if (pendingJsDialogs.TryRemove(handle, out var d)) d.TrySetResult(false);
        if (pendingFileDialogs.TryRemove(handle, out var f)) f.TrySetResult(new string[0]);
    }

    // ---- UI thread ----

    private void ThreadMain()
    {
        try
        {
            // The overlay may already own a WinForms window in this process; the mode can then no longer be changed, which is harmless.
            try { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); } catch (Exception ex) { Log.W("HTML surface exception mode: " + ex.Message); }
            Application.ThreadException += OnThreadException;
            form = new HostForm();
            _ = form.Handle;   // create the window handle on this thread now: BeginInvoke from the game's threads needs it as soon as Start returns
            paintTimer = new System.Windows.Forms.Timer { Interval = PaintIntervalMs };
            paintTimer.Tick += (_, __) => PaintBrowsers();
            paintTimer.Start();
            ready.Set();
            Application.Run(form);
        }
        catch (Exception ex)
        {
            startupFailure = ex;
            Log.W("HTML surface host failed: " + ex);
            ready.Set();
        }
        finally
        {
            foreach (var b in browsers.Values.ToArray()) b.Dispose();
            browsers.Clear();
            paintTimer?.Dispose();
            Application.ThreadException -= OnThreadException;
        }
    }

    private void Run(Action action)
    {
        if (disposed) return;
        var f = form;
        if (f == null || !f.IsHandleCreated) return;   // Start (which waits for the form) has not succeeded
        try { f.BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    /// <summary>Every call from the game (input, scripts, scrolling, size) may change what the page shows, so it marks the browser dirty; the timer paints a dirty browser only.</summary>
    private void With(uint handle, Action<BrowserSession> action) => Run(() => { if (browsers.TryGetValue(handle, out var s)) { s.Dirty = true; action(s); } });

    private void HookBrowserEvents(BrowserSession s)
    {
        s.Browser.Navigating += (_, args) =>
        {
            if (s.AllowNextNavigation) { s.AllowNextNavigation = false; return; }
            args.Cancel = true;
            RequestNavigation(s, args.Url?.AbsoluteUri ?? "", null, true);
        };
        s.Browser.DocumentCompleted += (_, args) =>
        {
            s.Dirty = true;
            ApplyCustomCss(s); ApplyZoom(s); HookFileInputs(s);
            var url = args.Url?.AbsoluteUri ?? s.Browser.Url?.AbsoluteUri ?? "";
            var title = s.Browser.DocumentTitle ?? "";
            Post(4505, N.Struct(48, b => { N.W32(b, 0, (int)s.Handle); Ptr(b, 8, Str(url)); Ptr(b, 16, Str("")); Ptr(b, 32, Str(title)); b[40] = 1; }));   // URLChanged: new navigation, not a redirect
            Post(4506, N.Struct(24, b => { N.W32(b, 0, (int)s.Handle); Ptr(b, 8, Str(url)); Ptr(b, 16, Str(title)); }));
            Post(4508, HandleStr(s.Handle, 16, title));
            Post(4510, N.Struct(8, b => { N.W32(b, 0, (int)s.Handle); b[4] = (byte)(s.Browser.CanGoBack ? 1 : 0); b[5] = (byte)(s.Browser.CanGoForward ? 1 : 0); }));
            PaintBrowser(s);
        };
        s.Browser.DocumentTitleChanged += (_, __) => Post(4508, HandleStr(s.Handle, 16, s.Browser.DocumentTitle ?? ""));
        s.Browser.NewWindow += (_, args) => { args.Cancel = true; Post(4507, HandleStr(s.Handle, 16, s.Browser.StatusText ?? "")); };
    }

    private void HookFileInputs(BrowserSession s)
    {
        var document = s.Browser.Document;
        if (document == null) return;
        foreach (HtmlElement element in document.GetElementsByTagName("input"))
        {
            if (!string.Equals(element.GetAttribute("type"), "file", StringComparison.OrdinalIgnoreCase) || element.GetAttribute("data-skynet-file-hooked") == "1") continue;
            element.SetAttribute("data-skynet-file-hooked", "1");
            element.Click += (_, args) =>
            {
                args.ReturnValue = false;
                var title = element.GetAttribute("title");
                if (string.IsNullOrWhiteSpace(title)) title = s.Browser.DocumentTitle ?? "";
                var files = ShowFileDialog(s.Handle, title, element.GetAttribute("value"));
                // MSHTML exposes a single legacy value property even when the document requested several files.
                if (files.Length > 0) { try { element.SetAttribute("value", files[0]); } catch (Exception ex) { Log.W("HTML file selection failed: " + ex.Message); } }
            };
        }
    }

    private static void RequestNavigation(BrowserSession s, string url, string? postData, bool redirect)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        s.PendingNavigation = new PendingNavigation(url, postData);
        Post(4503, N.Struct(40, b => { N.W32(b, 0, (int)s.Handle); Ptr(b, 8, Str(url)); Ptr(b, 16, Str("")); Ptr(b, 24, Str(postData)); b[32] = (byte)(redirect ? 1 : 0); }));
    }

    private void PaintBrowsers()
    {
        foreach (var s in browsers.Values.ToArray())
            if (!s.Background && s.Dirty && s.Browser.Document != null) { s.Dirty = false; PaintBrowser(s); }
    }

    private static void PaintBrowser(BrowserSession s)
    {
        var width = s.Browser.ClientSize.Width; var height = s.Browser.ClientSize.Height;
        if (width <= 0 || height <= 0) return;
        try
        {
            using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bitmap))
                {
                    g.Clear(Color.White);
                    var hdc = g.GetHdc();
                    try
                    {
                        var rect = new NativeRect { Left = 0, Top = 0, Right = width, Bottom = height };
                        var unknown = Marshal.GetIUnknownForObject(s.Browser.ActiveX);
                        try { if (OleDraw(unknown, 1, hdc, ref rect) != 0) s.Browser.DrawToBitmap(bitmap, new Rectangle(0, 0, width, height)); }
                        finally { Marshal.Release(unknown); }
                    }
                    finally { g.ReleaseHdc(hdc); }
                }
                var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var rowBytes = checked(width * 4);
                    s.EnsurePixelBuffer(checked(rowBytes * height));
                    for (var row = 0; row < height; row++)
                    {
                        var sourceRow = data.Stride >= 0 ? row : height - row - 1;
                        CopyMemory(IntPtr.Add(s.PixelBuffer, row * rowBytes), IntPtr.Add(data.Scan0, sourceRow * Math.Abs(data.Stride)), (UIntPtr)(uint)rowBytes);
                    }
                    s.PageSerial++;
                    var scale = BitConverter.GetBytes(s.DpiScale * s.PageScale);
                    Post(4502, N.Struct(56, b =>
                    {
                        N.W32(b, 0, (int)s.Handle); Ptr(b, 8, (long)s.PixelBuffer); N.W32(b, 16, width); N.W32(b, 20, height);
                        N.W32(b, 32, width); N.W32(b, 36, height);   // update rectangle = the whole page; scroll 0,0
                        scale.CopyTo(b, 48); N.W32(b, 52, (int)s.PageSerial);
                    }));
                }
                finally { bitmap.UnlockBits(data); }
            }
        }
        catch (Exception ex) { Log.W("HTML surface paint failed: " + ex.Message); }
    }

    private static void ApplyCustomCss(BrowserSession s)
    {
        var document = s.Browser.Document;
        var head = document?.GetElementsByTagName("head").Cast<HtmlElement>().FirstOrDefault();
        if (string.IsNullOrWhiteSpace(s.UserCss) || head == null) return;
        var style = document!.CreateElement("style");
        style.SetAttribute("type", "text/css");
        style.InnerText = s.UserCss;
        head.AppendChild(style);
    }

    private static void ApplyZoom(BrowserSession s)
    {
        if (s.Browser.Document?.Body == null) return;
        s.Browser.Document.Body.Style = (s.Browser.Document.Body.Style ?? "") + ";zoom:" + (s.DpiScale * s.PageScale).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + ";";
        s.Dirty = true;
    }

    private static void ExecuteScript(BrowserSession s, string script)
    {
        if (string.IsNullOrWhiteSpace(script) || s.Browser.Document == null) return;
        try { s.Browser.Document.InvokeScript("eval", new object[] { script }); }
        catch (Exception ex) { Log.W("HTML JavaScript failed: " + ex.Message); }
    }

    private static float ClampScale(float v) => float.IsNaN(v) || float.IsInfinity(v) ? 1f : Math.Max(0.25f, Math.Min(4f, v));
    private static string JavaScriptString(string v) => (v ?? "").Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "\\r").Replace("\n", "\\n");

    private static int MouseMessage(int button, bool down, bool dbl)
    {
        switch (button)
        {
            case 1: return dbl ? 0x0206 : down ? 0x0204 : 0x0205;
            case 2: return dbl ? 0x0209 : down ? 0x0207 : 0x0208;
            default: return dbl ? 0x0203 : down ? 0x0201 : 0x0202;
        }
    }

    private static IntPtr MakeLParam(int low, int high) => new IntPtr((high << 16) | (low & 0xFFFF));
    private static void OnThreadException(object sender, ThreadExceptionEventArgs args) => Log.W("HTML surface UI exception: " + args.Exception);

    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("ole32.dll")] private static extern int OleDraw(IntPtr pUnk, int dwAspect, IntPtr hdcDraw, ref NativeRect lprcBounds);
    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] private static extern void CopyMemory(IntPtr destination, IntPtr source, UIntPtr length);

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }

    private sealed class HostForm : Form
    {
        public HostForm()
        {
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000); Size = new Size(DefaultWidth, DefaultHeight); Opacity = 0;
        }
        protected override bool ShowWithoutActivation => true;
    }

    /// <summary>A WebBrowser whose script alert / confirm boxes (IDocHostShowUI) are handed to the game as HTML_JSAlert_t / HTML_JSConfirm_t.</summary>
    private sealed class SurfaceWebBrowser : WebBrowser
    {
        private readonly Func<string, bool, bool> showJavaScriptDialog;
        public SurfaceWebBrowser(Func<string, bool, bool> show) { showJavaScriptDialog = show; }
        public object ActiveX => ActiveXInstance;
        protected override WebBrowserSiteBase CreateWebBrowserSiteBase() => new Site(this, showJavaScriptDialog);

        private sealed class Site : WebBrowserSite, IDocHostShowUI
        {
            private readonly Func<string, bool, bool> show;
            public Site(WebBrowser host, Func<string, bool, bool> show) : base(host) { this.show = show; }

            public int ShowMessage(IntPtr hwnd, string text, string caption, uint type, string helpFile, uint helpContext, out int result)
            {
                var kind = type & 0x0f;                       // MB_OK = 0, anything else asks a question
                var accepted = show(text ?? "", kind != 0);
                result = kind == 0 ? 1 : kind == 4 ? (accepted ? 6 : 7) : (accepted ? 1 : 2);   // IDOK, IDYES / IDNO, IDOK / IDCANCEL
                return 0;
            }

            public int ShowHelp(IntPtr hwnd, string helpFile, uint command, uint data, NativePoint mousePosition, object dispatchObjectHit) => 1;
        }
    }

    private sealed class BrowserSession : IDisposable
    {
        public BrowserSession(uint handle, SurfaceWebBrowser browser, string userAgent, string userCss) { Handle = handle; Browser = browser; UserAgent = userAgent ?? ""; UserCss = userCss ?? ""; }

        public readonly uint Handle;
        public readonly SurfaceWebBrowser Browser;
        public readonly string UserAgent, UserCss;
        public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public PendingNavigation? PendingNavigation;
        public bool AllowNextNavigation, Background, Dirty;
        public float DpiScale = 1f, PageScale = 1f;
        public int MouseX, MouseY, PixelCapacity;
        public IntPtr PixelBuffer;
        public uint PageSerial;

        public void EnsurePixelBuffer(int size)
        {
            if (size <= PixelCapacity && PixelBuffer != IntPtr.Zero) return;
            if (PixelBuffer != IntPtr.Zero) Marshal.FreeHGlobal(PixelBuffer);
            PixelBuffer = Marshal.AllocHGlobal(size);
            PixelCapacity = size;
        }

        /// <summary>The game may still read the last frame it was told about: the buffer is freed 5 s after the browser is gone.</summary>
        public void ReleasePixelBufferDeferred()
        {
            var buffer = PixelBuffer;
            PixelBuffer = IntPtr.Zero; PixelCapacity = 0;
            if (buffer == IntPtr.Zero) return;
            System.Threading.Tasks.Task.Delay(5000).ContinueWith(_ => { try { Marshal.FreeHGlobal(buffer); } catch { } }, System.Threading.Tasks.TaskScheduler.Default);
        }

        public void Dispose()
        {
            Browser.Dispose();
            if (PixelBuffer != IntPtr.Zero) { Marshal.FreeHGlobal(PixelBuffer); PixelBuffer = IntPtr.Zero; }
        }
    }

    private sealed class PendingNavigation
    {
        public PendingNavigation(string url, string? postData) { Url = url; PostData = postData; }
        public string Url { get; }
        public string? PostData { get; }
    }

    private sealed class PendingJsDialog : IDisposable
    {
        private readonly ManualResetEventSlim completed = new ManualResetEventSlim(false);
        private int result;
        public bool Wait(TimeSpan timeout) => completed.Wait(timeout) && Volatile.Read(ref result) == 1;
        public void TrySetResult(bool accepted) { Interlocked.Exchange(ref result, accepted ? 1 : -1); completed.Set(); }
        public void Dispose() => completed.Dispose();
    }

    private sealed class PendingFileDialog : IDisposable
    {
        private readonly ManualResetEventSlim completed = new ManualResetEventSlim(false);
        private string[] selected = new string[0];
        public string[] Wait(TimeSpan timeout) => completed.Wait(timeout) ? Volatile.Read(ref selected) : new string[0];
        public void TrySetResult(string[] files) { Interlocked.Exchange(ref selected, files ?? new string[0]); completed.Set(); }
        public void Dispose() => completed.Dispose();
    }

    [ComImport, Guid("C4D244B0-D43E-11CF-893B-00AA00BDCE1A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDocHostShowUI
    {
        [PreserveSig]
        int ShowMessage(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string text, [MarshalAs(UnmanagedType.LPWStr)] string caption, uint type, [MarshalAs(UnmanagedType.LPWStr)] string helpFile, uint helpContext, out int result);

        [PreserveSig]
        int ShowHelp(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string helpFile, uint command, uint data, NativePoint mousePosition, [MarshalAs(UnmanagedType.IDispatch)] object dispatchObjectHit);
    }
}
