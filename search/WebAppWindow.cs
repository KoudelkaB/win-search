using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace search
{
    /// <summary>
    /// Top-level window hosting one of the single-file HTML apps copied to WebApps next to the
    /// exe (from the external/singleHtmlApps submodule, https://github.com/KoudelkaB/singleHtmlApps).
    ///
    /// Windows: Avalonia's NativeWebView runs WebView2, driven through its CoreWebView2 - the
    /// page comes from a virtual https host mapped to the local folder.
    ///
    /// Linux: <see cref="WebAppServer"/> serves pages on loopback, shown by WebKitGTK
    /// inside this window, in a native web dialog, or - without WebKitGTK - in the default browser.
    /// </summary>
    internal sealed class WebAppWindow : Window
    {
        /// <summary>
        /// Must use a reserved TLD that is never resolved. A ".local" name made every navigation
        /// wait ~2 s for a multicast DNS lookup before the virtual host mapping served the page.
        /// </summary>
        const string HostName = "webapps.file-search-manager.example";
        internal const string Origin = "https://" + HostName + "/";

        static readonly Lazy<string> runtimeVersion = new(() =>
        {
            if (!OperatingSystem.IsWindows()) return null;
            try { return CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch { return null; } // Runtime not installed or WebView2Loader.dll missing
        });
        static readonly Lazy<string> windowsProfile = new(() =>
            WebAppProfile.Prepare(Path.GetDirectoryName(UserDataPaths.For(WebAppProfile.FolderName))));

        /// <summary>How Linux shows the pages: inside this window, a native dialog, or a browser</summary>
        enum LinuxHost { Embedded, Dialog, Browser }

        static readonly Lazy<LinuxHost> linuxHost = new(() =>
        {
            try
            {
                var info = Avalonia.Platform.WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebKitGtk);
                if (info.IsSupported && info.IsInstalled)
                {
                    if (info.SupportedScenarios.HasFlag(WebViewEmbeddingScenario.NativeControlHost)) return LinuxHost.Embedded;
                    if (info.SupportedScenarios.HasFlag(WebViewEmbeddingScenario.NativeDialog)) return LinuxHost.Dialog;
                }
                else $"WebKitGTK unavailable: {info.UnavailableReason}".Debug();
            }
            catch (Exception e) { $"WebKitGTK probe failed: {e.Message}".Debug(); }
            return LinuxHost.Browser;
        });

        /// <summary>
        /// The pages are styled for a browser (16 px text); this brings them close to the 12 px
        /// UI of the main window, leaving more of the window to the file content.
        /// Ctrl+wheel changes it and the choice is kept per app with the window size (WebAppLayoutStore).
        /// </summary>
        internal const double DefaultZoom = 0.8;

        static bool shuttingDown;
        static readonly List<WebAppWindow> openWindows = new();

        // Measure the app, not body/scrollHeight: body's 100svh minimum would prevent
        // shrinking after returning from Scientific or Programmer to Standard.
        internal const string CalculatorSizeScript = """
            (() => {
                window.addEventListener('DOMContentLoaded', () => {
                    const app = document.querySelector('.app');
                    if (!app || !window.chrome?.webview) return;
                    // Keep the preferred width across zoom/resize. Measuring the temporary
                    // mobile breakpoint here would otherwise trap the window in a narrow layout.
                    const preferredWidth = parseFloat(getComputedStyle(app).maxWidth) || app.getBoundingClientRect().width;
                    let timer, previous = '';
                    const report = () => {
                        const body = getComputedStyle(document.body);
                        const bounds = app.getBoundingClientRect();
                        const width = Math.ceil(Math.max(bounds.width, app.scrollWidth, preferredWidth) +
                            parseFloat(body.paddingLeft) + parseFloat(body.paddingRight) + 2);
                        const height = Math.ceil(bounds.height + parseFloat(body.paddingTop) + parseFloat(body.paddingBottom) + 2);
                        const key = width + ':' + height;
                        if (key === previous) return;
                        previous = key;
                        chrome.webview.postMessage({ calculatorSize: { width, height } });
                    };
                    const queue = () => { clearTimeout(timer); timer = setTimeout(report, 50); };
                    new ResizeObserver(queue).observe(app);
                    window.addEventListener('resize', queue);
                    document.fonts.ready.then(queue);
                    queue();
                }, { once: true });
            })();
            """;

        readonly NativeWebView view = new();
        readonly string page;
        readonly DispatcherTimer saveLayout;
        Size? calculatorContentSize;
        bool closed, started, opened;
        string serverToken;
        double zoom;
        IntPtr controller; //ICoreWebView2Controller (Windows), not owned

        public static bool IsBrowserAvailable => !OperatingSystem.IsWindows() || !string.IsNullOrWhiteSpace(runtimeVersion.Value);

        public static bool IsWebApp(string app) => app == Apps.Calculator;

        internal static Action<string> OpenOverride;

        public static void Open(string page)
        {
            if (OpenOverride != null)
            {
                OpenOverride(page);
                return;
            }
            if (!OperatingSystem.IsWindows() && linuxHost.Value != LinuxHost.Embedded)
            {
                OpenOutside(page);
                return;
            }
            new WebAppWindow(page).Show();
        }

        /// <summary>
        /// The web apps no longer start a browser process ahead of time: Avalonia's WebView
        /// creates its own environment per window. Kept as the hook the main window calls.
        /// </summary>
        internal static void Prewarm(Window host) { }

        /// <summary>Close every web app window and stop the loopback server</summary>
        internal static void Shutdown()
        {
            shuttingDown = true;
            foreach (var window in openWindows.ToArray())
                try { window.Close(); } catch { }
            WebAppServer.Shutdown();
        }

        /// <summary>
        /// Linux without an embeddable WebKitGTK: a native web dialog, or the default browser
        /// </summary>
        static void OpenOutside(string page)
        {
            var layout = WebAppLayoutStore.Load(page);
            string token = null;
            NativeWebDialog dialog = null;
            GtkWebDialogWindow gtk = null;
            // The page posts one message at a time, so they come in order
            void Receive(string message)
            {
                try
                {
                    using var json = JsonDocument.Parse(message);
                    if (json.RootElement.TryGetProperty("zoom", out var z) && z.TryGetDouble(out var value))
                    {
                        gtk?.SetZoom(value);
                        WebAppLayoutStore.Update(page, l => l.Zoom = Math.Round(value, 2));
                    }
                    else if (dialog != null && DialogCalculatorSize(json.RootElement, layout.Zoom) is var (width, height))
                        Dispatcher.UIThread.Post(() => dialog.Resize(width, height));
                }
                catch { }
            }
            string Register(bool hostZoom) => WebAppServer.Register(page, layout.Zoom, hostZoom, Receive, out token);

            if (linuxHost.Value == LinuxHost.Dialog)
            {
                var url = Register(hostZoom: true);
                try
                {
                    dialog = new NativeWebDialog
                    {
                        Title = TitleFor(page, null),
                        // What Show(owner) would take from the main window
                        DefaultBackground = App.MainWindowOrNull?.Background is ISolidColorBrush b ? b.Color : Colors.White
                    };
                    dialog.EnvironmentRequested += ConfigureEnvironment;
                    gtk = new GtkWebDialogWindow(dialog, layout.Zoom);
                    dialog.Closing += (_, __) => WebAppServer.Unregister(token);
                    dialog.NavigationCompleted += async (_, __) =>
                    {
                        try
                        {
                            var title = await dialog.InvokeScript("document.title");
                            dialog.Title = TitleFor(page, title?.Trim('"'));
                        }
                        catch { }
                    };
                    // The calculator starts as wide as its desktop layout needs at the saved zoom,
                    // as on Windows - measured in the narrow layout, it would keep it
                    var w = page == Apps.Calculator ? (int)Math.Round(760 * layout.Zoom / DefaultZoom) : layout.Width is > 200 ? (int)layout.Width : 1280;
                    var h = page == Apps.Calculator ? 860 : layout.Height is > 150 ? (int)layout.Height : 860;
                    dialog.Resize(w, h);
                    // No owner: on its own like the Windows version - a transient window would stay
                    // above the main window and be minimized with it
                    dialog.Show();
                    dialog.Navigate(new Uri(url));
                    return;
                }
                catch (Exception e)
                {
                    $"native web dialog failed, using the browser: {e.Message}".Debug();
                    WebAppServer.Unregister(token);
                    dialog = null;
                    gtk = null;
                }
            }
            // A browser tab gets CSS zoom from the page itself
            var browserUrl = Register(hostZoom: false);
            try { Shell.OpenDefault(browserUrl); }
            catch (Exception e) { $"opening {browserUrl} in the browser failed: {e.Message}".Debug(); }
        }

        /// <summary>
        /// Size of the web dialog for a calculatorSize report: the page size in CSS px at the
        /// zoom it was measured with, and the margin of the dialog. Null for other messages.
        /// </summary>
        internal static (int Width, int Height)? DialogCalculatorSize(JsonElement message, double zoom)
        {
            if (!message.TryGetProperty("calculatorSize", out var size) ||
                !size.TryGetProperty("width", out var w) || !w.TryGetDouble(out var width) ||
                !size.TryGetProperty("height", out var h) || !h.TryGetDouble(out var height) ||
                !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return null;
            if (size.TryGetProperty("zoom", out var z) && z.TryGetDouble(out var measured) && measured > 0) zoom = measured;
            return ((int)Math.Ceiling(width * zoom) + 16, (int)Math.Ceiling(height * zoom) + 16);
        }

        static void ConfigureEnvironment(object sender, WebViewEnvironmentRequestedEventArgs e)
        {
            switch (e)
            {
                case WindowsWebView2EnvironmentRequestedEventArgs webView2:
                    webView2.UserDataFolder = windowsProfile.Value;
                    break;
                case GtkWebViewEnvironmentRequestedEventArgs gtk:
                    gtk.BaseDataDirectory = UserDataPaths.For("WebKit");
                    gtk.BaseCacheDirectory = Path.Combine(UserDataPaths.For("WebKit"), "cache");
                    break;
            }
        }

        WebAppWindow(string page)
        {
            this.page = page;
            Title = TitleFor(page, null);
            Icon = App.MainWindowOrNull?.Icon;
            var layout = WebAppLayoutStore.Load(page);
            zoom = layout.Zoom;
            // Calculator fits its content after navigation; ignore sizes saved by the old
            // generic 1280px window. Scale the initial width so a saved zoom starts in the
            // desktop layout as well, before the page can report its actual dimensions.
            Width = page == Apps.Calculator ? 760 * layout.Zoom / DefaultZoom : layout.Width is > 200 ? layout.Width : 1280;
            Height = page == Apps.Calculator ? 860 : layout.Height is > 150 ? layout.Height : 860;
            if (layout.Maximized) WindowState = WindowState.Maximized;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            // Kept on every resize, not only on close - the main window can end the process first
            saveLayout = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background,
                (_, __) => SaveLayout()) { IsEnabled = false };
            Resized += (_, __) => LayoutChanged();
            PropertyChanged += (_, e) =>
            {
                if (e.Property != WindowStateProperty) return;
                LayoutChanged();
                Dispatcher.UIThread.Post(FitCalculator, DispatcherPriority.Loaded);
            };
            ScalingChanged += (_, __) => Dispatcher.UIThread.Post(FitCalculator, DispatcherPriority.Loaded);
            Closing += (_, __) => { if (saveLayout.IsEnabled || opened) SaveLayout(); };
            view.EnvironmentRequested += ConfigureEnvironment;
            view.AdapterCreated += async (_, e) => await Start(e);
            view.NavigationCompleted += async (_, e) =>
            {
                //The Windows path names the window from CoreWebView2.DocumentTitleChanged
                if (OperatingSystem.IsWindows() || closed) return;
                try { Title = TitleFor(page, (await view.InvokeScript("document.title"))?.Trim('"')); }
                catch { }
            };
            Opened += (_, __) =>
            {
                opened = true;
                openWindows.Add(this);
            };
            Closed += (_, __) =>
            {
                closed = true;
                openWindows.Remove(this);
                saveLayout.Stop();
                WebAppServer.Unregister(serverToken);
            };
            //Attaching the view can request its environment immediately. Register every
            //handler first so the initial browser uses our profile and navigation setup.
            Content = view;
        }

        void LayoutChanged()
        {
            saveLayout.Stop();
            if (opened) saveLayout.Start(); // Not for the size set while opening
        }

        void SaveLayout()
        {
            saveLayout.Stop();
            if (WindowState == WindowState.Minimized) return; // Would forget that it was maximized
            var maximized = WindowState == WindowState.Maximized;
            var size = ClientSize;
            var currentZoom = CurrentZoom();
            WebAppLayoutStore.Update(page, layout =>
            {
                if (!maximized && size.Width > 0 && size.Height > 0)
                {
                    layout.Width = Math.Round(size.Width);
                    layout.Height = Math.Round(size.Height);
                }
                layout.Maximized = maximized;
                layout.Zoom = Math.Round(currentZoom, 2);
            });
        }

        void FitCalculator()
        {
            if (calculatorContentSize is not Size content || !opened || WindowState != WindowState.Normal ||
                view.Bounds.Width <= 0 || view.Bounds.Height <= 0) return;
            var frameSize = FrameSize ?? ClientSize;
            var frame = new Size(Math.Max(0, frameSize.Width - view.Bounds.Width), Math.Max(0, frameSize.Height - view.Bounds.Height));
            var scaling = RenderScaling;
            var current = new Rect(Position.X / scaling, Position.Y / scaling, frameSize.Width, frameSize.Height);
            var bounds = CalculatorBoundsFor(content, CurrentZoom(), frame, current, CurrentWorkArea());
            var clientWidth = bounds.Width - (frameSize.Width - ClientSize.Width);
            var clientHeight = bounds.Height - (frameSize.Height - ClientSize.Height);
            if (Math.Abs(Width - clientWidth) > 1) Width = clientWidth;
            if (Math.Abs(Height - clientHeight) > 1) Height = clientHeight;
            Position = new PixelPoint((int)Math.Round(bounds.X * scaling), (int)Math.Round(bounds.Y * scaling));
        }

        internal static Rect CalculatorBoundsFor(Size content, double zoom, Size frame, Rect current, Rect workArea)
        {
            var width = Math.Min(Math.Ceiling(content.Width * zoom + frame.Width), workArea.Width);
            var height = Math.Min(Math.Ceiling(content.Height * zoom + frame.Height), workArea.Height);
            return new Rect(Math.Clamp(current.Left, workArea.Left, workArea.Right - width),
                Math.Clamp(current.Top, workArea.Top, workArea.Bottom - height), width, height);
        }

        Rect CurrentWorkArea()
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen == null) return new Rect(0, 0, 1920, 1080);
            var scaling = screen.Scaling;
            var area = screen.WorkingArea;
            return new Rect(area.X / scaling, area.Y / scaling, area.Width / scaling, area.Height / scaling);
        }

        void ReceiveCalculatorSize(string json)
        {
            try
            {
                using var message = JsonDocument.Parse(json);
                if (!message.RootElement.TryGetProperty("calculatorSize", out var size) ||
                    !size.TryGetProperty("width", out var w) || !w.TryGetDouble(out var width) ||
                    !size.TryGetProperty("height", out var h) || !h.TryGetDouble(out var height) ||
                    !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;
                calculatorContentSize = new Size(width, height);
                FitCalculator();
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        }

        /// <summary>
        /// The page in the UI language of the application (a localized page reads it)
        /// </summary>
        internal static string UrlFor(string page)
            => Origin + page + "?lang=" + Uri.EscapeDataString(CultureInfo.CurrentUICulture.Name);

        static string TitleFor(string page, string title)
            => string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(page) : title;

        async Task Start(WebViewAdapterEventArgs adapter)
        {
            if (closed || shuttingDown || started) return;
            started = true;
            if (!OperatingSystem.IsWindows())
            {
                var url = WebAppServer.Register(page, zoom, false, ReceiveServerMessage, out serverToken);
                view.Navigate(new Uri(url));
                return;
            }

            CoreWebView2 core;
            try
            {
                if ((adapter.TryGetPlatformHandle() ?? view.TryGetPlatformHandle()) is not IWindowsWebView2PlatformHandle handle
                    || handle.CoreWebView2 == IntPtr.Zero)
                    throw new InvalidOperationException("The WebView2 control is not available.");
                core = CoreWebView2.CreateFromComICoreWebView2(handle.CoreWebView2);
                controller = handle.CoreWebView2Controller;
                SetZoom(zoom);
                core.SetVirtualHostNameToFolderMapping(HostName,
                    Path.Combine(AppContext.BaseDirectory, "WebApps"), CoreWebView2HostResourceAccessKind.Deny);
                if (page == Apps.Calculator) await core.AddScriptToExecuteOnDocumentCreatedAsync(CalculatorSizeScript);
                if (closed || shuttingDown) return;
            }
            catch (Exception e)
            {
                $"Web app {page} initialization failed: {e}".Debug();
                if (closed || shuttingDown) return;
                await MessageDialog.Show(this, e.Message, Title, MessageDialogButtons.Ok, MessageDialogIcon.Error);
                Close();
                return;
            }

            core.DocumentTitleChanged += (_, __) => Title = TitleFor(page, core.DocumentTitle);
            core.WebMessageReceived += (_, e) =>
            {
                if (e.Source.StartsWith(Origin, StringComparison.OrdinalIgnoreCase))
                {
                    if (page == Apps.Calculator) ReceiveCalculatorSize(e.WebMessageAsJson);
                }
            };
            var delivered = false;
            core.NavigationCompleted += (_, e) =>
            {
                // Focus the page on the first successful navigation.
                if (delivered || !e.IsSuccess) return;
                delivered = true;
                view.Focus();
            };
            core.Navigate(UrlFor(page));
        }

        /// <summary>A message the page posted to the loopback server (Linux)</summary>
        void ReceiveServerMessage(string json) => Dispatcher.UIThread.Post(() =>
        {
            if (closed) return;
            try
            {
                using var message = JsonDocument.Parse(json);
                if (message.RootElement.TryGetProperty("zoom", out var z) && z.TryGetDouble(out var value))
                {
                    zoom = value;
                    LayoutChanged();
                    FitCalculator();
                }
                else if (message.RootElement.TryGetProperty("calculatorSize", out _)) ReceiveCalculatorSize(json);
            }
            catch (JsonException) { }
        });

        /// <summary>
        /// ICoreWebView2Controller get_ZoomFactor/put_ZoomFactor (vtable slots 7 and 8 after
        /// IUnknown, IsVisible and Bounds) - the WebView2 SDK cannot wrap an existing controller
        /// </summary>
        unsafe double CurrentZoom()
        {
            if (!OperatingSystem.IsWindows() || controller == IntPtr.Zero) return zoom;
            try
            {
                var vtable = *(IntPtr**)controller;
                double value;
                var hr = ((delegate* unmanaged[Stdcall]<IntPtr, double*, int>)vtable[7])(controller, &value);
                if (hr >= 0 && double.IsFinite(value) && value > 0) zoom = value;
            }
            catch { }
            return zoom;
        }

        unsafe void SetZoom(double value)
        {
            zoom = value;
            if (controller == IntPtr.Zero) return;
            try
            {
                var vtable = *(IntPtr**)controller;
                ((delegate* unmanaged[Stdcall]<IntPtr, double, int>)vtable[8])(controller, value);
            }
            catch { }
        }
    }


    /// <summary>
    /// Zoom and window size of one web app, kept when the user changes them
    /// </summary>
    internal sealed class WebAppLayout
    {
        public double Zoom { get; set; } = WebAppWindow.DefaultZoom;
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Maximized { get; set; }
    }

    /// <summary>
    /// WebAppLayout per app page, e.g. {"calculator.html":{"Zoom":0.8,"Width":1280,...}}
    /// </summary>
    internal static class WebAppLayoutStore
    {
        static readonly string Path = UserDataPaths.For("webapp-windows.json");
        static readonly object gate = new();

        public static WebAppLayout Load(string page)
        {
            lock (gate)
            {
                var layout = Read().GetValueOrDefault(page) ?? new WebAppLayout();
                if (layout.Zoom is < 0.25 or > 5) layout.Zoom = WebAppWindow.DefaultZoom;
                return layout;
            }
        }

        public static void Update(string page, Action<WebAppLayout> change)
        {
            lock (gate)
            {
                try
                {
                    var all = Read();
                    var layout = all.GetValueOrDefault(page) ?? new WebAppLayout();
                    change(layout);
                    all[page] = layout;
                    File.WriteAllText(Path, JsonSerializer.Serialize(all));
                }
                catch (Exception e) { $"saving web app layout failed: {e.Message}".Debug(); }
            }
        }

        static Dictionary<string, WebAppLayout> Read()
        {
            try { return JsonSerializer.Deserialize<Dictionary<string, WebAppLayout>>(File.ReadAllText(Path)) ?? new(); }
            catch { return new(); }
        }
    }
}
