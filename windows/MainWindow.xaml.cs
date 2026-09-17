using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace DeepSeek
{
    // Pass-through cmdlet for live streaming: forwards each pipeline object's
    // text to the tool card immediately, then passes the object downstream
    // untouched (Out-String still does the final formatted rendering).
    // Needed because Format*/Out-String buffer until upstream completes.
    [Cmdlet("Write", "LiveStream")]
    public sealed class LiveStreamCmdlet : Cmdlet
    {
        public static Action<string>? Sink;

        [Parameter(ValueFromPipeline = true)]
        public PSObject? InputObject { get; set; }

        protected override void ProcessRecord()
        {
            var o = InputObject;
            try { Sink?.Invoke(o?.ToString() ?? ""); } catch { }
            WriteObject(o);
        }
    }

    public partial class MainWindow : Window
    {
        // Serialize native executions: concurrent dispatches QUEUE on this gate
        // instead of being silently dropped (a drop leaves the planner waiting
        // forever and misattributes later results).
        private readonly SemaphoreSlim _execGate = new(1, 1);
        // ---- Async lane (P1-b): background jobs bypass _execGate entirely.
        // DSX cannot rebuild the host, so async execution must live here. ----
        private readonly ConcurrentDictionary<string, AsyncJobEntry> _asyncJobs = new();
        private static readonly TimeSpan AsyncJobMaxAge = TimeSpan.FromMinutes(30);
        // Dispatch-received timestamps: lets FeedResultBackAsync log host-side latency
        // (splits any feedback lag into host-ms vs bridge-ms definitively).
        private readonly ConcurrentDictionary<string, long> _execStartMs = new();
        private long _lastDropTimestamp = 0;
        private long _lastInjectTicks = 0;
        private PromptWindow? _promptWindow;

        // DSX built-in plugin host (native; no CDP / no debug port / no external process)
        private PluginHost? _pluginHost;

        // Persistent runspace: kills per-command powershell.exe spawn (~200-500ms each).
        // Session persists across commands (cwd, variables, $env:), commands stay serialized via _execGate.
        private Runspace? _runspace;
        private readonly object _poolLock = new();
        private readonly DeepSeekApiClient _apiClient = new();
        private readonly CancellationTokenSource _windowCts = new();

        private Runspace GetRunspace(bool isWarmup = false)
        {
            lock (_poolLock)
            {
                if (_windowCts.Token.IsCancellationRequested)
                {
                    return _runspace!;
                }

                if (_runspace != null &&
                    _runspace.RunspaceStateInfo.State != RunspaceState.Opened)
                {
                    try { _runspace.Dispose(); } catch {}
                    _runspace = null;
                }
                if (_runspace != null) return _runspace;

                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string projectsDir = Path.Combine(userProfile, "Documents", "Projects");
                string workingDir = Directory.Exists(projectsDir) ? projectsDir : userProfile;
                string localBin = Path.Combine(userProfile, ".local", "bin");
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string programsBin = Path.Combine(appData, "Programs");

                var iss = InitialSessionState.CreateDefault();
                iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
                iss.Commands.Add(new SessionStateCmdletEntry("Write-LiveStream", typeof(LiveStreamCmdlet), null));
                var rs = RunspaceFactory.CreateRunspace(iss);
                rs.Open();

                // One-time session setup (persists for all later commands)
                try
                {
                    using var init = System.Management.Automation.PowerShell.Create();
                    init.Runspace = rs;
                    Func<string, string> q = s => "'" + s.Replace("'", "''") + "'";
                    init.AddScript($"Set-Location -LiteralPath {q(workingDir)}; $env:PATH = {q(localBin)} + ';' + {q(programsBin)} + ';' + $env:PATH");
                    init.Invoke();
                    init.Streams.ClearStreams();
                }
                catch (Exception ex)
                {
                    App.Log($"[Runspace] init script warning: {ex.Message}");
                }

                try { EnsureThreadJobCompat(rs); } catch (Exception ex) { App.Log($"[Runspace] ThreadJob compat: {ex.Message}"); }
                string warmupSuffix = isWarmup ? " (background warmup)" : "";
                App.Log($"[Runspace] persistent runspace opened (cwd={workingDir}){warmupSuffix}");
                _runspace = rs;
                return rs;
            }
        }

        public MainWindow()
        {
            App.Log("MainWindow.ctor enter");
            InitializeComponent();
            App.Log("MainWindow.ctor InitializeComponent done");

            // Ensure window boundaries never overflow primary screen working area
            try
            {
                var workArea = SystemParameters.WorkArea;
                if (workArea.Width > 0 && workArea.Height > 0)
                {
                    Width = Math.Min(1180, workArea.Width - 40);
                    Height = Math.Min(700, workArea.Height - 40);
                    Left = workArea.Left + (workArea.Width - Width) / 2;
                    Top = workArea.Top + (workArea.Height - Height) / 2;
                    App.Log($"Window size adjusted to: {Width}x{Height} at [{Left}, {Top}]");
                }
            }
            catch (Exception ex)
            {
                App.Log($"WorkArea adjust error: {ex.Message}");
            }

            try
            {
                string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (File.Exists(exePath))
                {
                    using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                    if (icon != null)
                    {
                        Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                            icon.Handle,
                            Int32Rect.Empty,
                            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log($"Icon load error: {ex.Message}");
            }

            // Global shortcut handler that works even when WebView2 is focused
            ComponentDispatcher.ThreadPreprocessMessage += ComponentDispatcher_ThreadPreprocessMessage;

            InitializeWebViewHotkeys();

            Loaded += MainWindow_Loaded;
            Closed += (s, e) =>
            {
                try { _windowCts.Cancel(); } catch {}
                try { lock (_poolLock) { _runspace?.Dispose(); _runspace = null; } } catch {}
                try { _apiClient.Dispose(); } catch {}
                try { _windowCts.Dispose(); } catch {}
            };

            // 异步静默预热 PowerShell Persistent Runspace，消除首个 Tool Call 的冷启动延迟
            Task.Run(() =>
            {
                try
                {
                    if (_windowCts.Token.IsCancellationRequested) return;
                    GetRunspace(isWarmup: true);
                }
                catch (Exception ex)
                {
                    App.Log($"[Runspace] warmup exception: {ex.Message}");
                }
            }, _windowCts.Token);

            // 初始化原生顶栏模式单选胶囊
            try
            {
                var cfg = PromptConfig.LoadOrCreate();
                SyncTopBarMode(cfg.ActiveMode);
            }
            catch (Exception ex)
            {
                App.Log($"[TopBar] init mode error: {ex.Message}");
            }

            WindowState = WindowState.Normal;
            App.Log("MainWindow.ctor exit");
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr pChangeFilterStruct);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
        private const int VK_CONTROL = 0x11;

        private long _lastHotkeyTicks = 0;
        private const long HotkeyDebounceTicks = 500 * TimeSpan.TicksPerMillisecond; // 500ms 防抖门

        private void InitializeWebViewHotkeys()
        {
            webView.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.I || args.Key == Key.P)
                {
                    bool isCtrl = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                    if (isCtrl)
                    {
                        long now = DateTime.UtcNow.Ticks;
                        if (now - _lastHotkeyTicks > HotkeyDebounceTicks)
                        {
                            _lastHotkeyTicks = now;
                            if (args.Key == Key.I)
                            {
                                App.Log("[Hotkey] Ctrl+I intercepted via webView.PreviewKeyDown");
                                Dispatcher.BeginInvoke(new Action(() => MenuInjectPrompt_Click(this, new RoutedEventArgs())));
                            }
                            else if (args.Key == Key.P)
                            {
                                App.Log("[Hotkey] Ctrl+P intercepted via webView.PreviewKeyDown");
                                Dispatcher.BeginInvoke(new Action(ShowPromptWindow));
                            }
                        }
                        args.Handled = true;
                    }
                }
            };

            webView.CoreWebView2InitializationCompleted += (sender, args) =>
            {
                try
                {
                    AttachControllerAcceleratorKeyPressed();
                }
                catch (Exception ex)
                {
                    App.Log($"[Hotkey] AttachControllerAcceleratorKeyPressed error: {ex.Message}");
                }
            };
        }

        private void AttachControllerAcceleratorKeyPressed()
        {
            var baseField = typeof(Microsoft.Web.WebView2.Wpf.WebView2).GetField("m_webview2Base", BindingFlags.Instance | BindingFlags.NonPublic);
            var baseObj = baseField?.GetValue(webView);
            if (baseObj == null) return;
            var ctrlProp = baseObj.GetType().GetProperty("CoreWebView2Controller", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            var controller = ctrlProp?.GetValue(baseObj) as CoreWebView2Controller;
            if (controller != null)
            {
                controller.AcceleratorKeyPressed += (sender, args) =>
                {
                    if (args.KeyEventKind == CoreWebView2KeyEventKind.KeyDown ||
                        args.KeyEventKind == CoreWebView2KeyEventKind.SystemKeyDown)
                    {
                        // 73 = 'I', 80 = 'P'
                        if (args.VirtualKey == 73 || args.VirtualKey == 80)
                        {
                            // 使用 Win32 GetAsyncKeyState 规避 WebView2 内部获焦时 WPF Keyboard.Modifiers 失步问题
                            bool isCtrl = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                            if (isCtrl)
                            {
                                long now = DateTime.UtcNow.Ticks;
                                if (now - _lastHotkeyTicks > HotkeyDebounceTicks)
                                {
                                    _lastHotkeyTicks = now;
                                    if (args.VirtualKey == 73)
                                    {
                                        App.Log("[Hotkey] Ctrl+I intercepted via webView.AcceleratorKeyPressed");
                                        Dispatcher.BeginInvoke(new Action(() => MenuInjectPrompt_Click(this, new RoutedEventArgs())));
                                    }
                                    else
                                    {
                                        App.Log("[Hotkey] Ctrl+P intercepted via webView.AcceleratorKeyPressed");
                                        Dispatcher.BeginInvoke(new Action(ShowPromptWindow));
                                    }
                                }
                                // 标记 Handled=true，阻止 Chromium 触发默认行为及冒泡回 WPF 消息泵导致二次触发
                                args.Handled = true;
                            }
                        }
                    }
                };
                App.Log("[Hotkey] CoreWebView2Controller.AcceleratorKeyPressed attached successfully");
            }
        }

        private const uint MSGFLT_ALLOW = 1;
        private const int SW_RESTORE = 9;

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var handle = new WindowInteropHelper(this).Handle;
            try
            {
                ChangeWindowMessageFilterEx(handle, App.WM_SHOW_DEEPSEEK, MSGFLT_ALLOW, IntPtr.Zero);
            }
            catch {}
            var source = HwndSource.FromHwnd(handle);
            source?.AddHook(WndProc);
            App.Log("MainWindow.OnSourceInitialized done, WndProc hook registered");
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if ((uint)msg == App.WM_SHOW_DEEPSEEK)
            {
                App.Log("[SingleInstance] Received WM_SHOW_DEEPSEEK message, restoring and activating window.");
                Dispatcher.Invoke(() =>
                {
                    if (WindowState == WindowState.Minimized)
                    {
                        WindowState = WindowState.Normal;
                    }
                    var handle = new WindowInteropHelper(this).Handle;
                    ShowWindow(handle, SW_RESTORE);
                    SetForegroundWindow(handle);
                    Activate();
                    Topmost = true;
                    Topmost = false;
                    Focus();
                });
                handled = true;
            }
            return IntPtr.Zero;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            App.Log("MainWindow_Loaded enter");
            await InitializeWebViewAsync();
            App.Log("MainWindow_Loaded exit");
        }

        private async Task InitializeWebViewAsync()
        {
            try
            {
                App.Log("InitializeWebViewAsync enter");
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string userDataFolder = Path.Combine(localAppData, "DeepSeek", "WebView2");
                Directory.CreateDirectory(userDataFolder);
                App.Log($"userDataFolder: {userDataFolder}");

                // Optional remote-debugging port (set DEEPSEEK_DEBUG_PORT to enable CDP introspection)
                var envOptions = new CoreWebView2EnvironmentOptions();
                string defaultArgs = "--disable-features=Translate,OptimizationHints,MediaRouter --enable-features=msEdgeFluentOverlayScrollbar --disable-background-timer-throttling";
                string? dbgPort = Environment.GetEnvironmentVariable("DEEPSEEK_DEBUG_PORT");
                if (!string.IsNullOrWhiteSpace(dbgPort))
                {
                    envOptions.AdditionalBrowserArguments = $"{defaultArgs} --remote-debugging-port={dbgPort} --remote-allow-origins=*";
                    App.Log($"[Debug] remote debugging enabled on port {dbgPort}");
                }
                else
                {
                    envOptions.AdditionalBrowserArguments = defaultArgs;
                }
                var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder, envOptions);
                App.Log("CoreWebView2Environment.CreateAsync done");

                // Retry if 0x800700AA occurs (e.g. if previous process was closed recently and lock is still releasing)
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        await webView.EnsureCoreWebView2Async(env);
                        break;
                    }
                    catch (System.Runtime.InteropServices.COMException comEx) when ((uint)comEx.ErrorCode == 0x800700AA && attempt < 3)
                    {
                        App.Log($"[WARN] EnsureCoreWebView2Async attempt {attempt} failed with 0x800700AA (Resource in use), retrying in 600ms...");
                        await Task.Delay(600);
                    }
                }
                App.Log("EnsureCoreWebView2Async done");
                AttachControllerAcceleratorKeyPressed();

                webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                webView.CoreWebView2.Settings.AreDevToolsEnabled = true;
                webView.CoreWebView2.Settings.IsBuiltInErrorPageEnabled = true;
                webView.CoreWebView2.Settings.IsZoomControlEnabled = true;

                // Load and apply saved zoom factor or optimal preset for screen
                double initialZoom = LoadSavedZoomFactor();
                webView.ZoomFactor = initialZoom;
                UpdateZoomDisplay(initialZoom);
                App.Log($"Applied initial zoom: {initialZoom}");

                webView.ZoomFactorChanged += (s, ev) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        UpdateZoomDisplay(webView.ZoomFactor);
                        SaveZoomFactor(webView.ZoomFactor);
                    });
                };

                // Open external links in user's default browser
                webView.CoreWebView2.NewWindowRequested += CoreWebView2_NewWindowRequested;

                // Handle messages sent from agent_bridge.js
                webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;

                // Inject api_sniff.js FIRST (read-only fetch/XHR sniffer, must wrap before page scripts run)
                // Dev-only: skipped entirely unless diagnostics are enabled (env/file flag, see App).
                if (App.DiagnosticsEnabled)
                {
                    string sniffScript = GetApiSniffScript();
                    if (!string.IsNullOrEmpty(sniffScript))
                    {
                        await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(sniffScript);
                        App.Log($"api_sniff.js script registered ({sniffScript.Length} chars)");
                    }
                    else
                    {
                        App.Log("[WARN] api_sniff.js not found, sniffer disabled");
                    }
                }
                else
                {
                    App.Log("api_sniff skipped (diagnostics off)");
                }

                // Inject agent_bridge.js on document created (guarantees execution on all page loads)
                string bridgeScript = GetAgentBridgeScript();
                if (!string.IsNullOrEmpty(bridgeScript))
                {
                    await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(bridgeScript);
                    App.Log($"agent_bridge.js script registered ({bridgeScript.Length} chars)");
                }

                // Inject DSX plugin runtime on document created (auto-restores after any navigation).
                // Plugins themselves are loaded by PluginHost once the DOM is ready (poll loop).
                string runtimeScript = GetPluginRuntimeScript();
                if (!string.IsNullOrEmpty(runtimeScript))
                {
                    await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(runtimeScript);
                    App.Log($"DSX plugin runtime registered ({runtimeScript.Length} chars)");
                }

                // Start the DSX built-in plugin host (watches Documents\DeepSeek-Agent\plugins).
                try
                {
                    _pluginHost = new PluginHost(EvalInUi, PluginHost.ResolvePluginDir());
                    _pluginHost.Start();
                }
                catch (Exception ex)
                {
                    App.Log($"[DSX] plugin host start failed: {ex.Message}");
                }

                // Navigate to DeepSeek
                App.Log("Navigating to https://chat.deepseek.com ...");
                webView.CoreWebView2.Navigate("https://chat.deepseek.com");
                App.Log("Navigate called successfully");
            }
            catch (Exception ex)
            {
                App.Log($"[ERROR] InitializeWebViewAsync failed: {ex}");
                MessageBox.Show($"初始化 WebView2 失败: {ex.Message}\n请确保已安装 Microsoft Edge WebView2 运行时。", "DeepSeek 启动错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static string ReadEmbeddedResourceOrFile(string resourceSuffix, params string[] fallbackDiskPaths)
        {
            // 1. 优先内存流直读程序集内嵌资源（零启动期磁盘探测与I/O）
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                foreach (string name in assembly.GetManifestResourceNames())
                {
                    if (name.EndsWith(resourceSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        using var stream = assembly.GetManifestResourceStream(name);
                        if (stream != null)
                        {
                            using var reader = new StreamReader(stream, Encoding.UTF8);
                            return reader.ReadToEnd();
                        }
                    }
                }
            }
            catch {}

            // 2. 调试或本地未内嵌时的磁盘回退探测
            foreach (var path in fallbackDiskPaths)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        return File.ReadAllText(path, Encoding.UTF8);
                    }
                }
                catch {}
            }
            return "";
        }

        private string GetAgentBridgeScript()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            return ReadEmbeddedResourceOrFile(
                "agent_bridge.js",
                Path.Combine(baseDir, "agent_bridge.js"),
                Path.Combine(baseDir, "..", "..", "..", "..", "agent_bridge.js")
            );
        }

        private string GetApiSniffScript()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            return ReadEmbeddedResourceOrFile(
                "api_sniff.js",
                Path.Combine(baseDir, "api_sniff.js"),
                Path.Combine(baseDir, "..", "..", "..", "..", "api_sniff.js")
            );
        }

        /// <summary>Marshals CoreWebView2.ExecuteScriptAsync onto the UI thread (thread-affine).</summary>
        private Task<string> EvalInUi(string js)
        {
            try
            {
                return Dispatcher.InvokeAsync(() => webView.CoreWebView2.ExecuteScriptAsync(js)).Task.Unwrap();
            }
            catch (Exception ex)
            {
                App.Log($"[DSX] eval marshal failed: {ex.Message}");
                return Task.FromResult("");
            }
        }

        private string GetPluginRuntimeScript()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return ReadEmbeddedResourceOrFile(
                "plugin-loader.js",
                Path.Combine(baseDir, "runtime", "plugin-loader.js"),
                Path.Combine(baseDir, "..", "..", "..", "..", "windows", "runtime", "plugin-loader.js"),
                Path.Combine(userProfile, "Documents", "Projects", "deepseek-agent-plugins", "runtime", "plugin-loader.js")
            );
        }

        private async void CoreWebView2_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                var root = doc.RootElement;
                if (!root.TryGetProperty("action", out var actionProp)) return;
                string action = actionProp.GetString() ?? "";

                // Diagnostic: record every bridge message except chatty js-log relays
                if (action != "log") App.Log($"[Bridge] <- action={action}");

                if (action == "log")
                {
                    string msg = root.TryGetProperty("message", out var msgProp) ? msgProp.GetString() ?? "" : "";
                    Trace.WriteLine($"[Agent JS Log] {msg}");
                }
                else if (action == "attachdiag")
                {
                    // Attachment-readiness signal diagnostics (dev only, dropped in trial builds)
                    if (!App.DiagnosticsEnabled) return;
                    var parts = new System.Collections.Generic.List<string>();
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (prop.Name == "action") continue;
                        parts.Add($"{prop.Name}={prop.Value}");
                    }
                    App.Log($"[ATTACHDIAG] {string.Join(" ", parts)}");
                }
                else if (action == "crashwatch")
                {
                    // Site tamper/crash page forensics (always logged, even in trial builds)
                    string url = root.TryGetProperty("url", out var cu) ? (cu.GetString() ?? "") : "";
                    string lastAction = root.TryGetProperty("lastAction", out var la) ? (la.GetString() ?? "") : "";
                    string ours = root.TryGetProperty("ours", out var o) ? o.GetString() ?? "" : "";
                    App.Log($"[CRASHWATCH] whale page visible url={url} lastAction={lastAction} ours={ours}");
                }
                else if (action == "plugins")
                {
                    // DSX plugin host diagnostics (list loaded plugins / runtime errors)
                    if (_pluginHost == null)
                    {
                        App.Log("[DSX] plugin host not started");
                        return;
                    }
                    var st = await _pluginHost.StatusAsync();
                    App.Log($"[DSX] status={(st.HasValue ? st.Value.GetRawText() : "unavailable")}");
                }
                else if (action == "apisniff")
                {
                    // Read-only network sniffer records (local log only, never leaves the machine)
                    string side = root.TryGetProperty("side", out var s) ? s.GetString() ?? "" : "";
                    string method = root.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
                    string url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                    string status = root.TryGetProperty("status", out var st) ? st.ToString() : "";
                    string ct = root.TryGetProperty("contentType", out var c) ? c.GetString() ?? "" : "";
                    string bodyKind = "", bodyPrev = "";
                    if (root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.Object)
                    {
                        if (b.TryGetProperty("kind", out var k)) bodyKind = k.GetString() ?? "";
                        if (b.TryGetProperty("preview", out var p)) bodyPrev = (p.GetString() ?? "").Replace("\r", " ").Replace("\n", " ");
                        else if (b.TryGetProperty("fields", out var f)) bodyPrev = string.Join(",", f.EnumerateArray().Select(x => x.GetString()));
                        else if (b.TryGetProperty("len", out var l)) bodyPrev = $"len={l}";
                    }
                    if (bodyPrev.Length > 1500 && (url.Contains("/api/v0/chat/completion") || url.Contains("/api/v0/file/upload_file")))
                        bodyPrev = bodyPrev.Substring(0, 12000) + "...[truncated]";
                    else if (bodyPrev.Length > 1500) bodyPrev = bodyPrev.Substring(0, 1500) + "...[truncated]";
                    string hnames = "";
                    if (root.TryGetProperty("headerNames", out var h) && h.ValueKind == JsonValueKind.Array)
                        hnames = string.Join(",", h.EnumerateArray().Select(x => x.GetString()));
                    string resBody = root.TryGetProperty("resBody", out var rb) ? ((rb.GetString() ?? "").Replace("\r", " ").Replace("\n", " ")) : "";
                    if (resBody.Length > 2000) resBody = resBody.Substring(0, 2000) + "...[truncated]";
                    App.Log($"[APISNIFF] {side} {method} {url} status={status} ct={ct} bodyKind={bodyKind} {bodyPrev} hnames=[{hnames}] resBody={resBody}");

                    // Track session/parent ids ONLY from real completion requests.
                    // Telemetry bodies carry unrelated message ids (e.g. 1) that are
                    // not valid parents and fork/break the thread server-side.
                    try
                    {
                        if (url.Contains("/api/v0/chat/completion") && root.TryGetProperty("body", out var bElem) && bElem.ValueKind == JsonValueKind.Object && bElem.TryGetProperty("preview", out var rawPrev))
                        {
                            string raw = rawPrev.GetString() ?? "";
                            if (raw.Contains("\"chat_session_id\""))
                            {
                                using var jd = JsonDocument.Parse(raw);
                                if (jd.RootElement.TryGetProperty("chat_session_id", out var sid))
                                    _apiClient.UpdateSessionState(sid.GetString(), null);
                                if (jd.RootElement.TryGetProperty("parent_message_id", out var pid) && pid.ValueKind == JsonValueKind.Number)
                                    _apiClient.UpdateSessionState(null, pid.GetInt32());
                            }
                        }
                    }
                    catch {}
                }
                else if (action == "attach_failed")
                {
                    string id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
                    string file = root.TryGetProperty("filename", out var fProp) ? fProp.GetString() ?? "" : "";
                    string reason = root.TryGetProperty("reason", out var rProp) ? rProp.GetString() ?? "" : "";
                    App.Log($"[AttachFailed] id={id} file={file} reason={reason}");
                    UpdateStatus("附件注入网页失败，已自动降级为文本通道", isWarning: true);
                }
                else if (action == "execute")
                {
                    string cmd = root.TryGetProperty("command", out var cmdProp) ? cmdProp.GetString() ?? "" : "";
                    string id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(cmd) && !string.IsNullOrEmpty(id))
                    {
                        bool isAsync = root.TryGetProperty("async", out var asyncProp) && asyncProp.ValueKind == JsonValueKind.True;
                        if (isAsync) { _ = StartAsyncJobAsync(id, cmd); }
                        else { _ = ExecuteLocalCommandAsync(id, cmd); }
                    }
                }
                else if (action == "write_file")
                {
                    string path = root.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
                    string content = root.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                    string id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(id))
                    {
                        _ = HandleFileWriteAsync(id, path, content);
                    }
                }
                else if (action == "job_poll")
                {
                    string jobId = root.TryGetProperty("jobId", out var jProp) ? jProp.GetString() ?? "" : "";
                    string pollId = root.TryGetProperty("id", out var iProp) ? iProp.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(jobId) && !string.IsNullOrEmpty(pollId))
                    {
                        _ = PollAsyncJobAsync(pollId, jobId);
                    }
                }
                else if (action == "paths_dropped")
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (now - _lastDropTimestamp < 400) return;
                    _lastDropTimestamp = now;

                    var droppedPaths = new System.Collections.Generic.List<string>();
                    if (e.AdditionalObjects != null)
                    {
                        foreach (var obj in e.AdditionalObjects)
                        {
                            if (obj is CoreWebView2FileSystemHandle handle)
                            {
                                if (!string.IsNullOrEmpty(handle.Path)) droppedPaths.Add(handle.Path);
                            }
                            else if (obj is CoreWebView2File file)
                            {
                                if (!string.IsNullOrEmpty(file.Path)) droppedPaths.Add(file.Path);
                            }
                        }
                    }
                    if (root.TryGetProperty("paths", out var pathsProp) && pathsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in pathsProp.EnumerateArray())
                        {
                            string? p = item.GetString();
                            if (!string.IsNullOrEmpty(p)) droppedPaths.Add(p);
                        }
                    }

                    App.Log($"[paths_dropped] Received {droppedPaths.Count} paths from WebView2: {string.Join(", ", droppedPaths)}");
                    if (droppedPaths.Count > 0)
                    {
                        string formatted = FormatPathsForTerminal(droppedPaths);
                        _ = InsertTextToChatAsync(formatted);
                    }
                }
                else if (action == "test_clipboard_paste")
                {
                    TryHandleFileDropClipboardPaste();
                }
                else if (action == "read_file")
                {
                    string path = root.TryGetProperty("path", out var rp) ? rp.GetString() ?? "" : "";
                    string reqId = root.TryGetProperty("reqId", out var rid) ? rid.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(reqId))
                    {
                        _ = HandleFileReadAsync(reqId, path);
                    }
                }
                else if (action == "hud_update")
                {
                    string text = root.TryGetProperty("text", out var tProp) ? tProp.GetString() ?? "" : "";
                    string color = root.TryGetProperty("color", out var cProp) ? cProp.GetString() ?? "" : "";
                    bool autoExec = root.TryGetProperty("autoExecute", out var aProp) && aProp.ValueKind == JsonValueKind.True;

                    Dispatcher.Invoke(() =>
                    {
                        if (!string.IsNullOrEmpty(text))
                        {
                            txtEngineStatus.Text = text;
                        }
                        if (!string.IsNullOrEmpty(color))
                        {
                            try
                            {
                                dotEngineStatus.Fill = new System.Windows.Media.SolidColorBrush(
                                    (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
                            }
                            catch { }
                        }
                        btnAutoExecToggle.Content = autoExec ? "自动执行: 开" : "自动执行: 关";
                        btnAutoExecToggle.Foreground = autoExec
                            ? new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#38BDF8"))
                            : new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#94A3B8"));
                    });
                }
                else if (action == "lead_status")
                {
                    string text = root.TryGetProperty("text", out var tProp) ? tProp.GetString() ?? "" : "";
                    int nFail = root.TryGetProperty("nFail", out var fProp) ? fProp.GetInt32() : 0;
                    int nRun = root.TryGetProperty("nRun", out var rProp) ? rProp.GetInt32() : 0;

                    Dispatcher.Invoke(() =>
                    {
                        if (!string.IsNullOrEmpty(text))
                        {
                            btnLeadPanel.Content = text;
                        }
                        if (nFail > 0)
                        {
                            btnLeadPanel.Foreground = new System.Windows.Media.SolidColorBrush(
                                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F87171"));
                        }
                        else if (nRun > 0)
                        {
                            btnLeadPanel.Foreground = new System.Windows.Media.SolidColorBrush(
                                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#38BDF8"));
                        }
                        else
                        {
                            btnLeadPanel.Foreground = new System.Windows.Media.SolidColorBrush(
                                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#CBD5E1"));
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[WebMessage Parse Error]: {ex.Message}");
            }
        }

        private async Task HandleFileWriteAsync(string id, string path, string content)
        {
            async Task RejectWriteAsync(string reason)
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    var payload = new { id = id, exitCode = 1, output = reason };
                    string json = JsonSerializer.Serialize(payload);
                    string js = $"window.__agentBridge && window.__agentBridge.onCommandResult({json});";
                    await webView.CoreWebView2.ExecuteScriptAsync(js);
                });
            }

            // Depth defense: reject UI-residue paths and suspicious near-empty writes.
            // Rejections ALWAYS feed back (never silent) so the planner can adjust.
            if (path.Contains("CopyDownload"))
            {
                App.Log($"[write_file] 路径污染拦截: {path}");
                await RejectWriteAsync($"[拒绝写入] 路径疑似携带页面按钮残留文本: {path}。请检查 fence 标注后重试，或改用 local_cmd 写入。");
                return;
            }
            if ((content?.Length ?? 0) < 8 && !path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                App.Log($"[write_file] 拒绝可疑空写入: {path} (content {content?.Length ?? 0} chars)");
                await RejectWriteAsync($"[拒绝写入] 内容过短({content?.Length ?? 0} 字符)且目标非 .txt：{path}。若确需写入请改用 local_cmd，或分步确认后重试。");
                return;
            }

            try
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string projectsDir = Path.Combine(userProfile, "Documents", "Projects");
                string workingDir = Directory.Exists(projectsDir) ? projectsDir : userProfile;

                string resolvedPath = path;
                if (resolvedPath.StartsWith("~"))
                {
                    resolvedPath = Path.Combine(userProfile, resolvedPath.TrimStart('~', '/', '\\'));
                }
                else if (!Path.IsPathRooted(resolvedPath))
                {
                    resolvedPath = Path.Combine(workingDir, resolvedPath);
                }

                string dir = Path.GetDirectoryName(resolvedPath) ?? workingDir;
                Directory.CreateDirectory(dir);

                await File.WriteAllTextAsync(resolvedPath, content, new UTF8Encoding(false));

                await Dispatcher.InvokeAsync(async () =>
                {
                    var payload = new
                    {
                        id = id,
                        exitCode = 0,
                        output = $"文件已成功直接落盘写入：{resolvedPath}（共 {Encoding.UTF8.GetByteCount(content ?? "")} 字节）。"
                    };
                    string json = JsonSerializer.Serialize(payload);
                    string js = $"window.__agentBridge && window.__agentBridge.onCommandResult({json});";
                    await webView.CoreWebView2.ExecuteScriptAsync(js);
                });
            }
            catch (Exception ex)
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    var payload = new
                    {
                        id = id,
                        exitCode = 1,
                        output = $"文件写入失败: {ex.Message} (路径: {path})"
                    };
                    string json = JsonSerializer.Serialize(payload);
                    string js = $"window.__agentBridge && window.__agentBridge.onCommandResult({json});";
                    await webView.CoreWebView2.ExecuteScriptAsync(js);
                });
            }
        }

        private async Task HandleFileReadAsync(string reqId, string path)
        {
            async Task ReplyAsync(bool ok, string content, string errMsg, long size, string resolvedPath)
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        var payload = new
                        {
                            reqId = reqId,
                            ok = ok,
                            content = content,
                            size = size,
                            path = resolvedPath,
                            error = errMsg
                        };
                        string json = JsonSerializer.Serialize(payload);
                        string js = $"window.__agentBridge && window.__agentBridge.onFileReadResult && window.__agentBridge.onFileReadResult({json});";
                        await webView.CoreWebView2.ExecuteScriptAsync(js);
                    }
                    catch (Exception ex) { Trace.WriteLine($"[read_file reply error]: {ex.Message}"); }
                });
            }

            try
            {
                string lower = path.ToLowerInvariant();
                string[] denyPatterns = { ".env", "credential", "secret", ".pem", ".key", "id_rsa", "github_config.json", ".token", ".pfx", "password" };
                foreach (var p in denyPatterns)
                {
                    if (lower.Contains(p))
                    {
                        App.Log($"[read_file] reject sensitive: {path}");
                        await ReplyAsync(false, "", $"拒绝读取敏感文件: {path}", 0, path);
                        return;
                    }
                }

                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string projectsDir = Path.Combine(userProfile, "Documents", "Projects");
                string workingDir = Directory.Exists(projectsDir) ? projectsDir : userProfile;

                string resolvedPath = path;
                if (resolvedPath.StartsWith("~"))
                {
                    resolvedPath = Path.Combine(userProfile, resolvedPath.TrimStart('~', '/', '\\'));
                }
                else if (!Path.IsPathRooted(resolvedPath))
                {
                    resolvedPath = Path.Combine(workingDir, resolvedPath);
                }

                if (!File.Exists(resolvedPath))
                {
                    await ReplyAsync(false, "", $"文件不存在: {resolvedPath}", 0, resolvedPath);
                    return;
                }

                var fi = new FileInfo(resolvedPath);
                const long MaxBytes = 2 * 1024 * 1024;
                if (fi.Length > MaxBytes)
                {
                    await ReplyAsync(false, "", $"文件过大 ({fi.Length} 字节 > {MaxBytes})", fi.Length, resolvedPath);
                    return;
                }

                string content = await File.ReadAllTextAsync(resolvedPath, new UTF8Encoding(false));
                await ReplyAsync(true, content, "", fi.Length, resolvedPath);
                App.Log($"[read_file] OK: {resolvedPath} ({fi.Length}B)");
            }
            catch (Exception ex)
            {
                await ReplyAsync(false, "", $"读取失败: {ex.Message}", 0, path);
            }
        }

        private async Task<bool> TryHandleBuiltInCommandAsync(string id, string command)
        {
            string trimmed = command.Trim();
            if (trimmed.Equals("agent-screenshot", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("agent-screenshot ", StringComparison.OrdinalIgnoreCase))
            {
                await CaptureScreenAndAttachAsync(id);
                return true;
            }
            if (trimmed.StartsWith("agent-attach ", StringComparison.OrdinalIgnoreCase))
            {
                string rest = trimmed.Substring("agent-attach ".Length).Trim();
                await HandleAgentAttachCommandAsync(id, rest);
                return true;
            }
            return false;
        }

        private async Task CaptureScreenAndAttachAsync(string id)
        {
            try
            {
                int screenWidth = (int)SystemParameters.PrimaryScreenWidth;
                int screenHeight = (int)SystemParameters.PrimaryScreenHeight;

                using var bitmap = new System.Drawing.Bitmap(screenWidth, screenHeight);
                using (var g = System.Drawing.Graphics.FromImage(bitmap))
                {
                    g.CopyFromScreen(0, 0, 0, 0, new System.Drawing.Size(screenWidth, screenHeight));
                }

                string tempPath = Path.Combine(Path.GetTempPath(), $"deepseek_screenshot_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.png");
                bitmap.Save(tempPath, System.Drawing.Imaging.ImageFormat.Png);

                byte[] fileBytes = await File.ReadAllBytesAsync(tempPath);
                string b64 = Convert.ToBase64String(fileBytes);
                string filename = Path.GetFileName(tempPath);
                string prompt = "屏幕截图已捕获，请查看附件图片进行分析与判断。";

                await Dispatcher.InvokeAsync(async () =>
                {
                    var attachPayload = new
                    {
                        id = id,
                        exitCode = 0,
                        isAttachment = true,
                        filename = filename,
                        mimeType = "image/png",
                        base64Data = b64,
                        prompt = prompt
                    };
                    string json = JsonSerializer.Serialize(attachPayload);
                    string js = $"window.__agentBridge && window.__agentBridge.onCommandResult({json});";
                    await webView.CoreWebView2.ExecuteScriptAsync(js);
                });
            }
            catch (Exception ex)
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    var payload = new
                    {
                        id = id,
                        exitCode = 1,
                        output = $"[错误] 原生截屏失败: {ex.Message}"
                    };
                    string json = JsonSerializer.Serialize(payload);
                    string js = $"window.__agentBridge && window.__agentBridge.onCommandResult({json});";
                    await webView.CoreWebView2.ExecuteScriptAsync(js);
                });
            }
        }

        private async Task HandleAgentAttachCommandAsync(string id, string arguments)
        {
            try
            {
                string filePath = arguments;
                string prompt = "文件已作为附件挂载，请直接阅读分析。";

                if (filePath.StartsWith("\""))
                {
                    int nextQuote = filePath.IndexOf('\"', 1);
                    if (nextQuote > 0)
                    {
                        string p = filePath.Substring(1, nextQuote - 1);
                        string remaining = filePath.Substring(nextQuote + 1).Trim();
                        filePath = p;
                        if (!string.IsNullOrEmpty(remaining))
                        {
                            prompt = remaining.Trim('\"');
                        }
                    }
                }
                else
                {
                    string[] parts = filePath.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0) filePath = parts[0];
                    if (parts.Length > 1) prompt = parts[1].Trim('\"');
                }

                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string projectsDir = Path.Combine(userProfile, "Documents", "Projects");
                string workingDir = Directory.Exists(projectsDir) ? projectsDir : userProfile;

                string resolvedPath = Environment.ExpandEnvironmentVariables(filePath);
                if (resolvedPath.StartsWith("~"))
                {
                    resolvedPath = Path.Combine(userProfile, resolvedPath.TrimStart('~', '/', '\\'));
                }
                else if (!Path.IsPathRooted(resolvedPath))
                {
                    resolvedPath = Path.Combine(workingDir, resolvedPath);
                }

                if (!File.Exists(resolvedPath))
                {
                    throw new FileNotFoundException($"文件不存在: {resolvedPath}");
                }

                byte[] fileBytes = await File.ReadAllBytesAsync(resolvedPath);
                string b64 = Convert.ToBase64String(fileBytes);
                string filename = Path.GetFileName(resolvedPath);
                string mime = GetMimeType(Path.GetExtension(resolvedPath));

                await Dispatcher.InvokeAsync(async () =>
                {
                    var attachPayload = new
                    {
                        id = id,
                        exitCode = 0,
                        isAttachment = true,
                        filename = filename,
                        mimeType = mime,
                        base64Data = b64,
                        prompt = prompt
                    };
                    string json = JsonSerializer.Serialize(attachPayload);
                    string js = $"window.__agentBridge && window.__agentBridge.onCommandResult({json});";
                    await webView.CoreWebView2.ExecuteScriptAsync(js);
                });
            }
            catch (Exception ex)
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    var payload = new
                    {
                        id = id,
                        exitCode = 1,
                        output = $"[错误] 挂载附件失败: {ex.Message}"
                    };
                    string json = JsonSerializer.Serialize(payload);
                    string js = $"window.__agentBridge && window.__agentBridge.onCommandResult({json});";
                    await webView.CoreWebView2.ExecuteScriptAsync(js);
                });
            }
        }

        private static string FormatErrorRecord(ErrorRecord e)
        {
            string msg = e.ErrorDetails?.Message ?? e.Exception?.Message ?? e.ToString();
            string at = e.InvocationInfo?.Line?.Trim() ?? "";
            if (!string.IsNullOrEmpty(at) && !msg.Contains(at))
                msg += $" (at: {at})";
            return msg;
        }

        // Scan discipline guard: unbounded recursive scans of huge roots take
        // minutes and always die at the 180s timeout. Reject with guidance so
        // the planner learns in one round. Escape hatch: #scan-ok comment.
        private static string? CheckScanDiscipline(string command, string userProfile)
        {
            string n = System.Text.RegularExpressions.Regex.Replace(
                command.ToLowerInvariant(), @"\s+", " ").Trim();
            if (n.Contains("#scan-ok")) return null;
            bool hasCmdlet = System.Text.RegularExpressions.Regex.IsMatch(n, @"\bget-childitem\b")
                || System.Text.RegularExpressions.Regex.IsMatch(n, @"(?:^|[;|&({\[])\s*(gci|dir|ls)\b");
            if (!hasCmdlet || !System.Text.RegularExpressions.Regex.IsMatch(n, @"-rec\w*")) return null;
            if (System.Text.RegularExpressions.Regex.IsMatch(n, @"-depth\s+\d+")) return null;

            string up = userProfile.ToLowerInvariant().TrimEnd('\\');
            string upRx = System.Text.RegularExpressions.Regex.Escape(up);
            bool hitsRoot =
                System.Text.RegularExpressions.Regex.IsMatch(n, upRx + @"(?=[""'\s]|$)") ||
                System.Text.RegularExpressions.Regex.IsMatch(n, @"[a-z]:\\(?=[""'\s]|$)") ||
                n.Contains("c:\\windows") || n.Contains("c:\\program files") ||
                n.Contains("$env:systemroot") || n.Contains("$env:windir") || n.Contains("$env:programfiles") ||
                n.Contains("~\"") || n.Contains("~'") || n.Contains("~ ") || n.EndsWith("~") ||
                n.Contains("$home\"") || n.Contains("$home'") || n.Contains("$home ") || n.EndsWith("$home") ||
                n.Contains("$env:userprofile\"") || n.Contains("$env:userprofile'") ||
                n.Contains("%userprofile%") ||
                n.Contains("hkcu:") || n.Contains("hklm:") || n.Contains("hkcr:") ||
                n.Contains("hku:") || n.Contains("hkcc:") || n.Contains("cert:") || n.Contains("wsman:");
            if (!hitsRoot) return null;

            string head = command.Length > 200 ? command.Substring(0, 200) + "..." : command;
            return "[本地安全护栏拦截，未执行] 无深度限制的大目录递归扫描通常跑几分钟且会被 180 秒超时砍掉。\n"
                + "规则：对用户目录根、盘符根、Windows/Program Files、注册表/证书区递归必须带 -Depth（建议≤3）；优先查 Desktop、Documents、Projects，禁扫 AppData。\n"
                + "改法示例：Get-ChildItem \"" + userProfile + "\\Documents\" -Recurse -Depth 3 -Filter \"*关键词*\" -ErrorAction SilentlyContinue\n"
                + "确需全量扫描时，在命令任意位置加注释 #scan-ok 豁免。\n"
                + "原命令：" + head;
        }

        private async Task ExecuteLocalCommandAsync(string id, string command)
        {
            // Scan discipline first: instant reject, never consumes queue slots.
            try
            {
                _execStartMs[id] = Environment.TickCount64;
                App.Log($"[Exec] id={id} cmdHead={command.Substring(0, Math.Min(300, command.Length))}");
            }
            catch { }
            string userProfileDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string? disciplineMsg = CheckScanDiscipline(command, userProfileDir);
            if (disciplineMsg != null)
            {
                App.Log($"[ScanGuard] rejected: {command.Substring(0, Math.Min(120, command.Length))}");
                await Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        var payload = new { id = id, exitCode = 1, output = disciplineMsg };
                        string jsonString = JsonSerializer.Serialize(payload);
                        string js = $"window.__agentBridge && window.__agentBridge.onCommandResult({jsonString});";
                        await webView.CoreWebView2.ExecuteScriptAsync(js);
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"[FeedResult Error]: {ex.Message}");
                    }
                });
                return;
            }

            bool gateTaken = false;
            try { gateTaken = await _execGate.WaitAsync(TimeSpan.FromSeconds(120)); } catch { gateTaken = false; }
            if (!gateTaken)
            {
                string qOut = "【本地执行排队超时（120 秒），上一条命令仍在运行，请稍后重试】";
                await Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        var payload = new { id = id, exitCode = 124, output = qOut };
                        string jsonString = JsonSerializer.Serialize(payload);
                        string js = $"window.__agentBridge && window.__agentBridge.onCommandResult({jsonString});";
                        await webView.CoreWebView2.ExecuteScriptAsync(js);
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"[FeedResult Error]: {ex.Message}");
                    }
                });
                return;
            }

            try
            {
                Console.WriteLine($"[Native Bridge] >>> EXECUTING COMMAND (ID: {id}):\n{command}");

                if (await TryHandleBuiltInCommandAsync(id, command))
                {
                    return;
                }

            string output = "";
            int exitCode = -1;

            try
            {
                // Persistent runspace execution: no powershell.exe spawn per command.
                // Out-String -Stream keeps console-like formatting; error stream mirrors old STDERR split.
                var runspace = GetRunspace();
                var outSb = new StringBuilder();
                var errSb = new StringBuilder();
                bool hadErrors = false;

                using var ps = System.Management.Automation.PowerShell.Create();
                ps.Runspace = runspace;
                ps.AddScript("$ProgressPreference='SilentlyContinue'; " + command);
                // Live tap BEFORE Out-String: Write-LiveStream forwards each object's
                // text immediately (Out-String would buffer until upstream completes).
                ps.AddCommand("Write-LiveStream");
                ps.AddCommand("Out-String").AddParameter("Width", 1024).AddParameter("Stream", true);

                // Live streaming: push each output/error line to the tool card as it
                // arrives (capped; the final result stays authoritative).
                int streamedChunks = 0;
                const int MaxStreamChunks = 1000;
                void StreamChunk(string chunk)
                {
                    if (string.IsNullOrEmpty(chunk)) return;
                    int n = Interlocked.Increment(ref streamedChunks);
                    if (n > MaxStreamChunks) return;
                    if (n == MaxStreamChunks)
                        chunk += "\n[实时流达到上限，后续输出完成后统一显示]";
                    string capturedId = id;
                    _ = Dispatcher.InvokeAsync(async () =>
                    {
                        for (int attempt = 0; attempt < 2; attempt++)
                        {
                            try
                            {
                                if (webView?.CoreWebView2 == null) return;
                                string payload = JsonSerializer.Serialize(new { id = capturedId, chunk = chunk });
                                await webView.CoreWebView2.ExecuteScriptAsync(
                                    $"window.__agentBridge && window.__agentBridge.onCommandStream({payload});");
                                return;
                            }
                            catch
                            {
                                if (attempt == 0) { try { await Task.Delay(300); } catch { } }
                            }
                        }
                    });
                }
                // Live tap sink (executions are serialized, one at a time).
                LiveStreamCmdlet.Sink = line => { if (!string.IsNullOrEmpty(line)) StreamChunk(line); };
                var outputCol = new PSDataCollection<PSObject>();
                outputCol.DataAdded += (sender, e) =>
                {
                    string? line = null;
                    if (sender is PSDataCollection<PSObject> col)
                    {
                        try { line = col[e.Index]?.ToString(); } catch { return; }
                    }
                    if (!string.IsNullOrEmpty(line)) StreamChunk(line);
                };
                ps.Streams.Error.DataAdded += (sender, e) =>
                {
                    string msg;
                    if (sender is PSDataCollection<ErrorRecord> errCol)
                    {
                        try { msg = FormatErrorRecord(errCol[e.Index]); }
                        catch { return; }
                        StreamChunk("[STDERR] " + msg);
                    }
                };

                System.Collections.Generic.IList<PSObject>? results = null;
                Exception? invokeEx = null;
                var invokeTask = Task.Run(() =>
                {
                    IAsyncResult ar;
                    try { ar = ps.BeginInvoke<PSObject, PSObject>(null, outputCol); }
                    catch (Exception ex) { invokeEx = ex; results = outputCol; return; }
                    try
                    {
                        // Wait indefinitely here; the outer 180s timeout stops the pipeline.
                        // Stop() unblocks this and EndInvoke surfaces partial output.
                        ar.AsyncWaitHandle.WaitOne();
                        try { ps.EndInvoke(ar); }
                        catch (Exception ex) { invokeEx = ex; }
                    }
                    finally { results = outputCol; }
                });
                var finished = await Task.WhenAny(invokeTask, Task.Delay(TimeSpan.FromSeconds(180)));
                bool timedOut = finished != invokeTask;
                if (timedOut)
                {
                    try { ps.Stop(); } catch { }
                    try { await invokeTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
                    exitCode = 124;
                    // Keep partial output captured before the stop.
                    if (results != null)
                    {
                        foreach (var o in results)
                        {
                            if (o != null) outSb.AppendLine(o.ToString());
                        }
                    }
                    foreach (var e in ps.Streams.Error)
                    {
                        errSb.AppendLine(FormatErrorRecord(e));
                    }
                    errSb.AppendLine("【命令执行超时中断 (超过 180 秒)】");
                }
                else
                {
                    await invokeTask;
                    if (invokeEx != null)
                    {
                        hadErrors = true;
                        errSb.AppendLine(invokeEx.Message);
                    }
                    if (results != null)
                    {
                        foreach (var o in results)
                        {
                            if (o != null) outSb.AppendLine(o.ToString());
                        }
                    }
                    if (ps.HadErrors) hadErrors = true;
                    foreach (var e in ps.Streams.Error)
                    {
                        hadErrors = true;
                        errSb.AppendLine(FormatErrorRecord(e));
                    }
                    exitCode = hadErrors ? 1 : 0;
                }
                LiveStreamCmdlet.Sink = null;

                string outStr = outSb.ToString();
                string errStr = errSb.ToString();

                if (!string.IsNullOrEmpty(outStr)) output += outStr;
                if (!string.IsNullOrEmpty(errStr))
                {
                    if (!string.IsNullOrEmpty(output)) output += "\n";
                    output += "[STDERR]:\n" + errStr;
                }

                if (string.IsNullOrWhiteSpace(output))
                {
                    output = "(命令执行完毕，无终端文字输出)";
                }

                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string baseDir = Path.Combine(localAppData, "DeepSeek");
                var routeResult = TerminalOutputRouter.Route(output, baseDir);
                await FeedResultBackAsync(
                    id,
                    exitCode,
                    routeResult.OutputText,
                    isAttachment: routeResult.IsAttachment,
                    filename: routeResult.Filename,
                    mimeType: routeResult.MimeType,
                    base64Data: routeResult.Base64Data,
                    prompt: routeResult.Prompt);
                return;
            }
            catch (Exception ex)
            {
                exitCode = -1;
                LiveStreamCmdlet.Sink = null;
                output = $"执行失败: {ex.Message}";
                App.Log($"[Execute] FAILED id={id} cmd-head={command.Substring(0, Math.Min(120, command.Length))} ex={ex}");
                await FeedResultBackAsync(id, exitCode, output);
            }
            }
            finally
            {
                LiveStreamCmdlet.Sink = null;
                if (gateTaken) { try { _execGate.Release(); } catch {} }
            }
        }

        private sealed class AsyncJobEntry
        {
            public string JobId = "";
            public DateTime StartedUtc = DateTime.UtcNow;
            public Runspace? Rs;
            public PowerShell? Ps;
            public Task? RunTask;
            public readonly StringBuilder Out = new();
            public readonly StringBuilder Err = new();
            public readonly object Sync = new();
            public volatile bool Done;
            public int ExitCode = -1;
        }

        private static string ThreadJobModuleDir()
        {
            try { return Path.Combine(AppContext.BaseDirectory, "Modules", "Microsoft.PowerShell.ThreadJob"); }
            catch { return ""; }
        }

        // P1-selftest-20260916b: import the HOST's own command assemblies (same version
        // as the SDK) into every runspace. Store PS7 manifests are version-incompatible
        // with this 7.4 host ("built-in module compatible with Core edition" load error),
        // so never point PSModulePath at WindowsApps. Called from EnsureThreadJobCompat,
        // which runs on ALL runspace paths (sync lane + async lane).
        private void EnsureHostCommandModules(Runspace rs)
        {
            try
            {
                using var ps = PowerShell.Create();
                ps.Runspace = rs;
                ps.AddScript(@"try { $b = Split-Path ([System.Reflection.Assembly]::GetAssembly([System.Management.Automation.PowerShell]).Location) -Parent; if (-not $b) { $b = Join-Path $env:LOCALAPPDATA 'DeepSeek-Agent' }; foreach ($d in 'Microsoft.PowerShell.Commands.Utility.dll','Microsoft.PowerShell.Commands.Management.dll','Microsoft.PowerShell.Security.dll') { $p = Join-Path $b $d; if (Test-Path -LiteralPath $p) { Import-Module -Name $p -ErrorAction SilentlyContinue } }; @(Get-Command Get-Date, Start-Sleep, Write-Output -ErrorAction SilentlyContinue).Count } catch { -1 }");
                var res = ps.Invoke();
                string cnt = "";
                try { foreach (var o in res) cnt += o?.ToString(); } catch { }
                App.Log($"[Runspace] HostModules: base=[{AppContext.BaseDirectory}] cmdlets={cnt}");
                ps.Streams.ClearStreams();
            }
            catch (Exception ex) { App.Log($"[Runspace] HostModules unavailable: {ex.Message}"); }
        }

        // P2-b: make in-command Start-Job work inside the hosted runspace by shimming
        // it onto Start-ThreadJob (same Job object model: Wait/Receive/Remove/Stop all work).
        private void EnsureThreadJobCompat(Runspace rs)
        {
            try
            {
                EnsureHostCommandModules(rs);
                string psd1 = Path.Combine(ThreadJobModuleDir(), "Microsoft.PowerShell.ThreadJob.psd1");
                if (!File.Exists(psd1)) { App.Log("[Runspace] ThreadJob module not bundled, skipping compat"); return; }
                Func<string, string> q = s => "'" + s.Replace("'", "''") + "'";
                using (var ps = PowerShell.Create())
                {
                    ps.Runspace = rs;
                    ps.AddScript($"Import-Module {q(psd1)} -Force -ErrorAction Stop; (Get-Command Start-ThreadJob -ErrorAction Stop) | Out-Null");
                    ps.Invoke();
                    if (ps.HadErrors) throw new InvalidOperationException("Start-ThreadJob not available after import");
                    ps.Streams.ClearStreams();
                }
                // P1-2b-20260916: cover BARE Start-ThreadJob too (it bypasses the shim).
                // Native -InitializationScript runs in every child runspace; feed it via
                // $PSDefaultParameterValues so ALL Start-ThreadJob calls get the host-DLL
                // preamble without rewriting user ScriptBlocks. (ScriptBlock values in
                // defaults get EVALUATED at bind time, hence the Create-wrapper + closure.)
                using (var ps = PowerShell.Create())
                {
                    ps.Runspace = rs;
                    ps.AddScript(@"
$global:STJInitText = 'try { $b = Split-Path ([System.Reflection.Assembly]::GetAssembly([System.Management.Automation.PowerShell]).Location) -Parent; if (-not $b) { $b = Join-Path $env:LOCALAPPDATA ''DeepSeek-Agent'' }; foreach ($d in ''Microsoft.PowerShell.Commands.Utility.dll'',''Microsoft.PowerShell.Commands.Management.dll'',''Microsoft.PowerShell.Security.dll'') { $p = Join-Path $b $d; if (Test-Path -LiteralPath $p) { Import-Module -Name $p -EA SilentlyContinue } } } catch { }'
$PSDefaultParameterValues['Start-ThreadJob:InitializationScript'] = { [scriptblock]::Create($global:STJInitText) }.GetNewClosure()
function global:Start-Job {
    [CmdletBinding(DefaultParameterSetName = 'sb')]
    param(
        [Parameter(Mandatory = $true, Position = 0)] [scriptblock] $ScriptBlock,
        [object[]] $ArgumentList,
        [string] $Name,
        [string] $WorkingDirectory,
        [scriptblock] $InitializationScript
    )
    $sb = $ScriptBlock
    if ($WorkingDirectory) {
        $cd = ""Set-Location -LiteralPath '$($WorkingDirectory.Replace(""'"", ""''""))'; ""
        $sb = [scriptblock]::Create($cd + $sb.ToString())
    }
    $initText = $global:STJInitText
    if ($InitializationScript) { $initText = $initText + '; & { ' + $InitializationScript.ToString() + ' }' }
    $p = @{ ScriptBlock = $sb; InitializationScript = ([scriptblock]::Create($initText)) }
    if ($ArgumentList) { $p.ArgumentList = $ArgumentList }
    if ($Name) { $p.Name = $Name }
    Microsoft.PowerShell.ThreadJob\Start-ThreadJob @p
}");
                    ps.Invoke();
                    if (ps.HadErrors) throw new InvalidOperationException("Start-Job shim install failed");
                    ps.Streams.ClearStreams();
                }
                App.Log("[Runspace] ThreadJob compat ready (Start-Job -> Start-ThreadJob)");
                // Zero-probe self-test: proves the shim + defaults InitScript REALLY work
                // in this trimmed runtime (gallery ThreadJob 2.1.0 was an empty
                // rename-shell; this guards regressions). Exercises REAL cmdlets
                // (Get-Date + Start-Sleep) on BOTH legs — a bare string passes even
                // when standard modules are missing, which hid the original bug.
                try
                {
                    using var tst = PowerShell.Create();
                    tst.Runspace = rs;
                    // P1-2b-20260916: two legs — shimmed Start-Job AND bare Start-ThreadJob
                    // (unqualified on purpose: proves real-world name resolution too).
                    string legOut1 = "", legErr1 = ""; bool legOk1 = false;
                    string legOut2 = "", legErr2 = ""; bool legOk2 = false;
                    using (var t1 = PowerShell.Create())
                    {
                        t1.Runspace = rs;
                        t1.AddScript("$tj = Start-Job { Get-Date | Out-Null; Start-Sleep -Milliseconds 200; 'SHIM-OK' }; $r = $tj | Wait-Job -Timeout 20 | Receive-Job; $tj | Remove-Job -Force -ErrorAction SilentlyContinue; $r");
                        var rr1 = t1.Invoke();
                        try { foreach (var o in rr1) legOut1 += (o?.ToString() ?? "") + "|"; } catch { }
                        try { foreach (var e in t1.Streams.Error) legErr1 += e.ToString() + " // "; } catch { }
                        legOk1 = !t1.HadErrors && legOut1.Contains("SHIM-OK");
                    }
                    using (var t2 = PowerShell.Create())
                    {
                        t2.Runspace = rs;
                        t2.AddScript("$tj = Start-ThreadJob { Get-Date | Out-Null; Start-Sleep -Milliseconds 200; 'BARE-OK' }; $r = $tj | Wait-Job -Timeout 20 | Receive-Job; $tj | Remove-Job -Force -ErrorAction SilentlyContinue; $r");
                        var rr2 = t2.Invoke();
                        try { foreach (var o in rr2) legOut2 += (o?.ToString() ?? "") + "|"; } catch { }
                        try { foreach (var e in t2.Streams.Error) legErr2 += e.ToString() + " // "; } catch { }
                        legOk2 = !t2.HadErrors && legOut2.Contains("BARE-OK");
                    }
                    if (legOk1 && legOk2)
                        App.Log("[Runspace] ThreadJob selftest: OK(shim+bare)");
                    else
                        App.Log($"[Runspace] ThreadJob selftest: FAIL shim=[{legOut1}] shimErr=[{legErr1}] bare=[{legOut2}] bareErr=[{legErr2}]");
                }
                catch (Exception ex) { App.Log($"[Runspace] ThreadJob selftest: EXCEPTION {ex.Message}"); }
            }
            catch (Exception ex) { App.Log($"[Runspace] ThreadJob compat unavailable: {ex.Message}"); }
        }

        private Runspace NewAgentRunspace()
        {
            var iss = InitialSessionState.CreateDefault();
            iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
            iss.Commands.Add(new SessionStateCmdletEntry("Write-LiveStream", typeof(LiveStreamCmdlet), null));
            var rs = RunspaceFactory.CreateRunspace(iss);
            rs.Open();
            try
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string projectsDir = Path.Combine(userProfile, "Documents", "Projects");
                string workingDir = Directory.Exists(projectsDir) ? projectsDir : userProfile;
                Func<string, string> q = s => "'" + s.Replace("'", "''") + "'";
                using var init = PowerShell.Create();
                init.Runspace = rs;
                init.AddScript($"Set-Location -LiteralPath {q(workingDir)}");
                init.Invoke();
                init.Streams.ClearStreams();
            }
            catch (Exception ex) { App.Log($"[AsyncJob] runspace init warning: {ex.Message}"); }
            try { EnsureThreadJobCompat(rs); } catch (Exception ex) { App.Log($"[AsyncJob] ThreadJob compat: {ex.Message}"); }
            return rs;
        }

        // P1-b: async lane. Runs on a DEDICATED runspace + Task, never touches _execGate,
        // so a 100s image task no longer blocks `dir`. Bridge polls via job_poll.
        private async Task StartAsyncJobAsync(string id, string command)
        {
            string jobId = "dsx-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var entry = new AsyncJobEntry { JobId = jobId };
            try { _execStartMs[id] = Environment.TickCount64; } catch { }
            try
            {
                entry.Rs = NewAgentRunspace();
                var ps = PowerShell.Create();
                ps.Runspace = entry.Rs;
                ps.AddScript("$ProgressPreference='SilentlyContinue'; " + command);
                entry.Ps = ps;
                var outCol = new PSDataCollection<PSObject>();
                outCol.DataAdded += (s, e) =>
                {
                    try
                    {
                        var c = s as PSDataCollection<PSObject>;
                        if (c == null) return;
                        lock (entry.Sync) { entry.Out.AppendLine(c[e.Index]?.ToString()); }
                    }
                    catch { }
                };
                ps.Streams.Error.DataAdded += (s, e) =>
                {
                    try
                    {
                        var c = s as PSDataCollection<ErrorRecord>;
                        if (c == null) return;
                        lock (entry.Sync) { entry.Err.AppendLine(FormatErrorRecord(c[e.Index])); }
                    }
                    catch { }
                };
                entry.RunTask = Task.Run(() =>
                {
                    try
                    {
                        var ar = ps.BeginInvoke<PSObject, PSObject>(null, outCol);
                        ar.AsyncWaitHandle.WaitOne();
                        try { ps.EndInvoke(ar); } catch (Exception ex) { lock (entry.Sync) { entry.Err.AppendLine(ex.Message); } }
                        entry.ExitCode = ps.HadErrors ? 1 : 0;
                    }
                    catch (Exception ex) { lock (entry.Sync) { entry.Err.AppendLine(ex.Message); } entry.ExitCode = -1; }
                    finally { entry.Done = true; }
                });
                _asyncJobs[jobId] = entry;
                App.Log($"[AsyncJob] started jobId={jobId} id={id}");
                await FeedResultBackAsync(id, 0, $"[后台任务已启动 job={jobId}]\n命令在独立通道运行，不占执行队列。进度自动轮询，完成后结果送回会话。", jobId: jobId, asyncAck: true);
            }
            catch (Exception ex)
            {
                try { entry.Ps?.Dispose(); } catch { }
                try { entry.Rs?.Dispose(); } catch { }
                App.Log($"[AsyncJob] start FAILED jobId={jobId}: {ex.Message}");
                await FeedResultBackAsync(id, 1, $"[后台任务启动失败] {ex.Message}");
            }
        }

        private async Task PollAsyncJobAsync(string id, string jobId)
        {
            try { _execStartMs[id] = Environment.TickCount64; } catch { }
            if (!_asyncJobs.TryGetValue(jobId, out var entry))
            {
                await FeedResultBackAsync(id, 1, $"[后台任务] job={jobId} 不存在（可能已完成并清理，或 app 重启后失效）。");
                return;
            }
            if (!entry.Done && DateTime.UtcNow - entry.StartedUtc > AsyncJobMaxAge)
            {
                try { entry.Ps?.Stop(); } catch { }
                entry.Done = true;
                entry.ExitCode = 124;
                lock (entry.Sync) { entry.Err.AppendLine("[后台任务超时中断 (超过 30 分钟)]"); }
            }
            string snapshot;
            lock (entry.Sync)
            {
                snapshot = entry.Out.ToString();
                if (entry.Err.Length > 0) snapshot += "\n[STDERR]:\n" + entry.Err.ToString();
            }
            if (snapshot.Length > 6000)
            {
                snapshot = snapshot.Substring(0, 3000)
                    + $"\n...[中间 {snapshot.Length - 6000} 字符省略，完成后给全量]...\n"
                    + snapshot.Substring(snapshot.Length - 3000);
            }
            if (!entry.Done)
            {
                await FeedResultBackAsync(id, 0, snapshot, jobId: jobId, jobRunning: true, jobPoll: true);
                return;
            }
            _asyncJobs.TryRemove(jobId, out _);
            try { entry.Ps?.Dispose(); } catch { }
            try { entry.Rs?.Dispose(); } catch { }
            string final = snapshot;
            if (string.IsNullOrWhiteSpace(final)) final = "(后台任务完成，无终端文字输出)";
            if (final.Length > 8000)
            {
                var (fbOut, fbPrompt, _) = await HandleOversizedOutputAsync(final);
                final = fbOut + "\n\n" + fbPrompt;
            }
            App.Log($"[AsyncJob] done jobId={jobId} exit={entry.ExitCode}");
            await FeedResultBackAsync(id, entry.ExitCode, final, jobId: jobId, jobDone: true);
        }

        // DeepSeek's frontend React ErrorBoundary crashes when rendering uploaded
        // attachments near ~10MB (shows the extension "whale" page). Cap uploads.
        private const int MaxUploadBytes = 5 * 1024 * 1024;

        // Shared helper: keeps huge payloads off the site (crashes its renderer) by
        // writing them to the local Projects dir and returning a head+tail summary.
        private async Task<(string FeedbackOutput, string Prompt, string? LocalPath)> HandleOversizedOutputAsync(string output)
        {
            string localDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Projects");
            Directory.CreateDirectory(localDir);
            string localPath = Path.Combine(localDir, $"agent_output_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.txt");
            await File.WriteAllTextAsync(localPath, output, Encoding.UTF8);
            double mb = Math.Round(Encoding.UTF8.GetByteCount(output) / 1048576.0, 1);
            string head = output.Substring(0, Math.Min(4000, output.Length));
            string tail = output.Length > 4000 ? output.Substring(output.Length - 4000) : "";
            string note = $"终端输出过大（共 {output.Length} 字符 / {mb} MB），为避免站点附件渲染崩溃，未走附件上传；完整内容已写入本地文件：\n{localPath}\n\n需要分析时请先用终端命令读取或过滤该文件（如 Get-Content -TotalCount 2000 或 Select-String），不要一次性整读。";
            string summary = tail.Length > 0
                ? head + "\n\n...[中间 " + (output.Length - 8000) + " 字符省略，完整内容见本地文件]...\n\n" + tail
                : head;
            return (summary, note, localPath);
        }

        private async Task FeedResultBackAsync(
            string id,
            int exitCode,
            string output,
            bool isAttachment = false,
            string? filename = null,
            string? mimeType = null,
            string? base64Data = null,
            string? prompt = null,
            string? jobId = null,
            bool jobRunning = false,
            bool asyncAck = false,
            bool jobDone = false,
            bool jobPoll = false)
        {
            // Host-side latency stamp: definitive split of feedback lag (host-ms vs bridge-ms).
            long execAt = 0;
            try { if (_execStartMs.TryRemove(id, out var t0)) execAt = t0; } catch { }
            long hostMs = execAt > 0 ? Environment.TickCount64 - execAt : -1;
            try { App.Log($"[FeedResult] id={id} exit={exitCode} outLen={(output?.Length ?? 0)} hostMs={hostMs} job={jobId ?? "-"}"); } catch { }
            if (App.DirectSendEnabled)
            {
                try
                {
                    DirectResult? direct = await TryDirectSendAsync(id, exitCode, output ?? "", isAttachment, filename, mimeType, base64Data, prompt);
                    if (direct != null && direct.Ok)
                    {
                        // Chain the next turn on OUR OWN reply id (page sniffing goes stale in direct mode).
                        if (direct.ReplyMessageId.HasValue)
                            _apiClient.UpdateSessionState(direct.SessionId, direct.ReplyMessageId.Value);
                        App.Log($"[DirectSend] Command {id} sent out-of-band directly to model.");
                        await Dispatcher.InvokeAsync(async () =>
                        {
                            try
                            {
                                string notifyJs = $"window.__agentBridge && window.__agentBridge.onDirectSendSuccess && window.__agentBridge.onDirectSendSuccess('{id}');";
                                await webView.CoreWebView2.ExecuteScriptAsync(notifyJs);
                            }
                            catch { }
                            try
                            {
                                string reply = direct.ReplyText ?? "";
                                if (reply.Length > 60000) reply = reply.Substring(0, 60000) + "\n...[回执过长已截断]";
                                string payload = JsonSerializer.Serialize(new { text = reply });
                                await webView.CoreWebView2.ExecuteScriptAsync(
                                    $"window.__agentBridge && window.__agentBridge.onDirectReply && window.__agentBridge.onDirectReply({payload});");
                            }
                            catch (Exception ex2)
                            {
                                App.Log($"[DirectSend] onDirectReply failed: {ex2.Message}");
                            }
                        });
                        return;
                    }
                }
                catch (Exception ex)
                {
                    App.Log($"[DirectSend] Exception: {ex.Message}, falling back to input box");
                }
            }

            await Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    var payload = new
                    {
                        id = id,
                        exitCode = exitCode,
                        output = output,
                        isAttachment = isAttachment,
                        hostMs = hostMs,
                        filename = filename,
                        mimeType = mimeType,
                        base64Data = base64Data,
                        prompt = prompt,
                        jobId = jobId,
                        jobRunning = jobRunning,
                        asyncAck = asyncAck,
                        jobDone = jobDone,
                        jobPoll = jobPoll
                    };
                    string jsonString = JsonSerializer.Serialize(payload);
                    string js = $"window.__agentBridge && window.__agentBridge.onCommandResult({jsonString});";
                    await webView.CoreWebView2.ExecuteScriptAsync(js);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[FeedResult Error]: {ex.Message}");
                }
            });
        }

        private void UpdateStatus(string message, bool isWarning = false)
        {
            App.Log($"[Status] {(isWarning ? "WARN: " : "")}{message}");
        }

        private async Task<DirectResult?> TryDirectSendAsync(
            string id,
            int exitCode,
            string output,
            bool isAttachment,
            string? filename,
            string? mimeType,
            string? base64Data,
            string? prompt)
        {
            if (webView?.CoreWebView2 == null) return null;

            string? token = await _apiClient.ExtractTokenAsync(webView.CoreWebView2);
            if (string.IsNullOrEmpty(token))
            {
                App.Log("[DirectSend] User token not available in localStorage");
                return null;
            }

            string sessionId = _apiClient.CurrentSessionId ?? "";
            if (string.IsNullOrEmpty(sessionId))
            {
                var match = System.Text.RegularExpressions.Regex.Match(webView.Source?.ToString() ?? "", @"/a/chat/s/([a-f0-9\-]+)");
                if (match.Success) sessionId = match.Groups[1].Value;
            }

            if (string.IsNullOrEmpty(sessionId))
            {
                App.Log("[DirectSend] Current chat session ID not found");
                return null;
            }

            // First message in a session has no parent (page sends null); mirror that.
            int? parentMsgId = _apiClient.LastMessageId;

            List<string>? refFileIds = null;
            if (isAttachment && !string.IsNullOrEmpty(base64Data))
            {
                byte[] fileBytes = Convert.FromBase64String(base64Data);
                string fileId = await _apiClient.UploadFileDirectAsync(fileBytes, filename ?? "attachment.bin", mimeType ?? "application/octet-stream", token);
                refFileIds = new List<string> { fileId };
            }

            string feedbackPrompt;
            if (isAttachment)
            {
                feedbackPrompt = $"[Tool Call 附件就绪]: {prompt ?? "相关数据已作为附件挂载。"}\n（附件: {filename}）\n\n请阅读并分析上述附件内容，继续进行下一步判断或直接给出回答。";
            }
            else
            {
                string note = string.IsNullOrEmpty(prompt) ? "" : prompt + "\n\n";
                feedbackPrompt = $"{note}[Tool Call Result (Exit: {exitCode})]:\n```\n{output}\n```\n请根据上述终端执行结果继续。若需继续执行请输出 ```local_cmd 代码块，若全部完成请给出最终解答。";
            }

            return await _apiClient.SendCompletionDirectAsync(sessionId, parentMsgId, feedbackPrompt, refFileIds, token);
        }

        private static string GetMimeType(string ext)
        {
            return ext.ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                ".svg" => "image/svg+xml",
                ".pdf" => "application/pdf",
                ".json" => "application/json",
                ".csv" => "text/csv",
                ".html" or ".htm" => "text/html",
                ".xml" => "application/xml",
                _ => "text/plain"
            };
        }

        private void CoreWebView2_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri))
            {
                Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
            }
        }

        private void MenuNewChat_Click(object sender, RoutedEventArgs e)
        {
            webView.CoreWebView2?.Navigate("https://chat.deepseek.com");
        }

        // JS probe: reports bridge install state and every candidate input element on the page
        private const string InjectProbeJs =
            "JSON.stringify({" +
            "hasBridge:!!window.__agentBridge," +
            "installed:!!window.__agentBridge," +
            "url:location.href," +
            "rs:document.readyState," +
            "hudBtn:!!document.getElementById('agent-toggle-btn')," +
            "scan:((window.__agentBridge && window.__agentBridge._debug && window.__agentBridge._debug.describeScan) ? window.__agentBridge._debug.describeScan() : null)," +
            "dsx:(window.__DSX ? {ready:window.__DSX.__ready,plugins:window.__DSX.list(),errors:window.__DSX.errors()} : null)," +
            "textareas:[...document.querySelectorAll('textarea')].map(t=>({id:t.id,cls:String(t.className).slice(0,50),ph:t.placeholder,dis:t.disabled}))," +
            "ces:[...document.querySelectorAll('[contenteditable]')].map(x=>({tag:x.tagName,cls:String(x.className).slice(0,50)}))" +
            "})";

        public void ShowPromptWindow()
        {
            Dispatcher.Invoke(() =>
            {
                if (_promptWindow != null && _promptWindow.IsLoaded)
                {
                    if (_promptWindow.WindowState == WindowState.Minimized)
                    {
                        _promptWindow.WindowState = WindowState.Normal;
                    }
                    _promptWindow.Activate();
                    _promptWindow.Focus();
                    return;
                }

                _promptWindow = new PromptWindow(this);
                _promptWindow.Closed += (s, e) => _promptWindow = null;
                _promptWindow.Show();
                _promptWindow.Activate();
            });
        }

        public async Task<bool> InjectPromptDirectAsync(string promptText)
        {
            if (webView?.CoreWebView2 == null)
            {
                App.Log("[InjectDirect] CoreWebView2 is null - window not ready");
                return false;
            }

            try
            {
                string escapedText = JsonSerializer.Serialize(promptText);
                string injectScript = $@"
(function() {{
    var text = {escapedText};
    if (window.__agentBridge && typeof window.__agentBridge.injectCustomPrompt === 'function') {{
        window.__agentBridge.injectCustomPrompt(text, true);
        return 'injected_via_bridge';
    }}
    if (window.__agentBridge && typeof window.__agentBridge.injectSystemPrompt === 'function') {{
        window.__agentBridge.injectSystemPrompt();
        return 'injected_via_system_prompt';
    }}
    var ta = document.querySelector('textarea');
    if (!ta) {{
        var ce = document.querySelector('[contenteditable=""true""]');
        if (ce) {{
            ce.focus();
            document.execCommand('selectAll', false, null);
            document.execCommand('insertText', false, text);
            return 'injected_contenteditable';
        }}
        return 'no_input_found';
    }}
    var setter = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, 'value')?.set;
    if (setter) {{
        setter.call(ta, text);
    }} else {{
        ta.value = text;
    }}
    ta.dispatchEvent(new Event('input', {{ bubbles: true }}));
    ta.dispatchEvent(new Event('change', {{ bubbles: true }}));
    setTimeout(function() {{
        var btn = document.querySelector('button[aria-label=""发送""], div[aria-label=""发送""], button.ds-send-btn, [class*=""send-button""]');
        if (btn && !btn.disabled) {{
            btn.click();
        }}
    }}, 80);
    return 'injected_native_fallback';
}})();";
                string res = await webView.CoreWebView2.ExecuteScriptAsync(injectScript);
                App.Log($"[InjectDirect] result: {res}");
                return !string.IsNullOrWhiteSpace(res) && !res.Contains("no_input_found");
            }
            catch (Exception ex)
            {
                App.Log($"[InjectDirect] ERROR {ex.Message}");
                return false;
            }
        }

        private async void MenuInjectPrompt_Click(object sender, RoutedEventArgs e)
        {
            // 防抖
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (nowMs - _lastInjectTicks < 1000)
            {
                App.Log("[Inject] debounced (double-fire)");
                return;
            }
            _lastInjectTicks = nowMs;
            App.Log("[Inject] hotkey or top-bar button received");

            try
            {
                var config = PromptConfig.LoadOrCreate();
                string promptToInject = config.AssembleFullPrompt();
                bool ok = await InjectPromptDirectAsync(promptToInject);
                App.Log($"[Inject] Direct inject completed, success={ok}");
            }
            catch (Exception ex)
            {
                App.Log($"[Inject] ERROR {ex.Message}");
            }
        }

        private void MenuConfigPrompt_Click(object sender, RoutedEventArgs e)
        {
            App.Log("[PromptConfig] MenuConfigPrompt_Click called");
            ShowPromptWindow();
        }

        public void SyncTopBarMode(string? modeKey)
        {
            Dispatcher.Invoke(() =>
            {
                string mode = (modeKey ?? "standard").ToLowerInvariant();
                if (mode == "ptc")
                {
                    topRbPtc.IsChecked = true;
                }
                else if (mode == "plan")
                {
                    topRbPlan.IsChecked = true;
                }
                else
                {
                    topRbStandard.IsChecked = true;
                }
            });
        }

        private async void TopMode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.RadioButton rb || rb.IsChecked != true) return;
            string modeKey = "standard";
            if (rb == topRbPtc) modeKey = "ptc";
            else if (rb == topRbPlan) modeKey = "plan";

            try
            {
                var cfg = PromptConfig.LoadOrCreate();
                cfg.ActiveMode = modeKey;
                PromptConfig.Save(cfg);
                App.Log($"[TopBar] Mode switched to {modeKey}");

                if (webView?.CoreWebView2 != null)
                {
                    bool isPlan = (modeKey == "plan");
                    string js = $@"
(function() {{
    try {{
        if (window.__setAgentMode && typeof window.__setAgentMode === 'function') {{
            window.__setAgentMode('{modeKey}');
        }}
        if (window.__agentBridge && typeof window.__agentBridge.setPlanMode === 'function') {{
            window.__agentBridge.setPlanMode({(isPlan ? "true" : "false")});
        }}
    }} catch(e) {{
        console.error('[TopBar] switch mode error', e);
    }}
}})();";
                    await webView.CoreWebView2.ExecuteScriptAsync(js);
                }
            }
            catch (Exception ex)
            {
                App.Log($"[TopBar] TopMode_Click error: {ex.Message}");
            }
        }

        private async void BtnAutoExecToggle_Click(object sender, RoutedEventArgs e)
        {
            if (webView?.CoreWebView2 == null) return;
            try
            {
                string js = @"
(function() {
    if (window.__agentBridge && typeof window.__agentBridge.toggleAutoExecute === 'function') {
        window.__agentBridge.toggleAutoExecute();
    }
})();";
                await webView.CoreWebView2.ExecuteScriptAsync(js);
            }
            catch (Exception ex)
            {
                App.Log($"[TopBar] BtnAutoExecToggle_Click error: {ex.Message}");
            }
        }

        private async void BtnLeadPanel_Click(object sender, RoutedEventArgs e)
        {
            if (webView?.CoreWebView2 == null) return;
            try
            {
                string js = @"
(function() {
    if (typeof window.__toggleLeadPanel === 'function') {
        window.__toggleLeadPanel();
    } else if (window.__DSX && typeof window.__DSX.togglePlugin === 'function') {
        window.__DSX.togglePlugin('agent-lead-panel');
    }
})();";
                await webView.CoreWebView2.ExecuteScriptAsync(js);
            }
            catch (Exception ex)
            {
                App.Log($"[TopBar] BtnLeadPanel_Click error: {ex.Message}");
            }
        }

        private void MenuReload_Click(object sender, RoutedEventArgs e)
        {
            webView.CoreWebView2?.Reload();
        }

        private async void MenuForceReload_Click(object sender, RoutedEventArgs e)
        {
            if (webView.CoreWebView2 != null)
            {
                await webView.CoreWebView2.ExecuteScriptAsync("location.reload(true);");
            }
        }

        public void SetZoom(double factor)
        {
            factor = Math.Round(Math.Clamp(factor, 0.4, 2.5), 2);
            if (webView?.CoreWebView2 != null)
            {
                webView.ZoomFactor = factor;
            }
            UpdateZoomDisplay(factor);
            SaveZoomFactor(factor);
        }

        private void UpdateZoomDisplay(double factor)
        {
            // 纯净模式：无顶栏缩放按钮，无需更新显示（缩放仍生效并持久化）
        }

        private void MenuZoomIn_Click(object sender, RoutedEventArgs e)
        {
            double current = webView?.ZoomFactor ?? 1.0;
            SetZoom(current + 0.1);
        }

        private void MenuZoomOut_Click(object sender, RoutedEventArgs e)
        {
            double current = webView?.ZoomFactor ?? 1.0;
            SetZoom(current - 0.1);
        }

        private void MenuZoomReset_Click(object sender, RoutedEventArgs e)
        {
            SetZoom(1.0);
        }

        private void MenuZoomFit_Click(object sender, RoutedEventArgs e)
        {
            SetZoom(0.85);
        }

        private static string GetSettingsFilePath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string folder = Path.Combine(appData, "DeepSeek");
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, "client_settings.json");
        }

        private static double LoadSavedZoomFactor()
        {
            try
            {
                string file = GetSettingsFilePath();
                if (File.Exists(file))
                {
                    string json = File.ReadAllText(file);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("zoomFactor", out var zProp) && zProp.TryGetDouble(out var z))
                    {
                        if (z >= 0.4 && z <= 2.5) return z;
                    }
                }
            }
            catch {}

            // Screen resolution heuristics: 1280x800 and 1366x768 screens benefit from 85% zoom
            if (SystemParameters.PrimaryScreenWidth <= 1366)
            {
                return 0.85;
            }
            return 1.0;
        }

        private static void SaveZoomFactor(double factor)
        {
            try
            {
                string file = GetSettingsFilePath();
                var dict = new System.Collections.Generic.Dictionary<string, object>
                {
                    ["zoomFactor"] = Math.Round(factor, 2)
                };
                File.WriteAllText(file, JsonSerializer.Serialize(dict));
            }
            catch {}
        }

        private void ComponentDispatcher_ThreadPreprocessMessage(ref MSG msg, ref bool handled)
        {
            const int WM_KEYDOWN = 0x0100;
            if (msg.message == WM_KEYDOWN)
            {
                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                int vk = (int)msg.wParam;

                if (ctrl)
                {
                    // 'V' (0x56) - Terminal-style file path paste
                    if (vk == 0x56)
                    {
                        if (TryHandleFileDropClipboardPaste())
                        {
                            handled = true;
                            return;
                        }
                    }
                    // VK_OEM_MINUS (189) or VK_SUBTRACT (109)
                    else if (vk == 0xBD || vk == 0x6D)
                    {
                        MenuZoomOut_Click(this, new RoutedEventArgs());
                        handled = true;
                    }
                    // VK_OEM_PLUS (187) or VK_ADD (107)
                    else if (vk == 0xBB || vk == 0x6B)
                    {
                        MenuZoomIn_Click(this, new RoutedEventArgs());
                        handled = true;
                    }
                    // '0' (48) or VK_NUMPAD0 (96)
                    else if (vk == 0x30 || vk == 0x60)
                    {
                        MenuZoomReset_Click(this, new RoutedEventArgs());
                        handled = true;
                    }
                    // 'I' (73)
                    else if (vk == 0x49)
                    {
                        MenuInjectPrompt_Click(this, new RoutedEventArgs());
                        handled = true;
                    }
                    // 'N' (78)
                    else if (vk == 0x4E)
                    {
                        MenuNewChat_Click(this, new RoutedEventArgs());
                        handled = true;
                    }
                    // 'R' (82)
                    else if (vk == 0x52)
                    {
                        if (shift)
                            MenuForceReload_Click(this, new RoutedEventArgs());
                        else
                            MenuReload_Click(this, new RoutedEventArgs());
                        handled = true;
                    }
                }
                else if (shift && vk == 0x2D) // Shift + VK_INSERT
                {
                    if (TryHandleFileDropClipboardPaste())
                    {
                        handled = true;
                        return;
                    }
                }
            }
        }

        private void Window_PreviewDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
        }

        private async void Window_PreviewDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (now - _lastDropTimestamp < 400)
                {
                    e.Handled = true;
                    return;
                }
                _lastDropTimestamp = now;

                string[]? files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0)
                {
                    e.Handled = true;
                    App.Log($"[WPF Drop] Received {files.Length} files: {string.Join(", ", files)}");
                    string formatted = FormatPathsForTerminal(files);
                    await InsertTextToChatAsync(formatted);
                }
            }
        }

        public static string FormatPathsForTerminal(System.Collections.Generic.IEnumerable<string> paths)
        {
            var list = new System.Collections.Generic.List<string>();
            foreach (var p in paths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                string path = p.Trim();
                if (path.StartsWith("\"") && path.EndsWith("\"") && path.Length >= 2)
                {
                    path = path.Substring(1, path.Length - 2).Trim();
                }
                if (path.Contains(' '))
                {
                    list.Add($"\"{path}\"");
                }
                else
                {
                    list.Add(path);
                }
            }
            if (list.Count == 0) return "";
            return string.Join(" ", list) + " ";
        }

        public async Task<bool> InsertTextToChatAsync(string text)
        {
            if (string.IsNullOrEmpty(text) || webView?.CoreWebView2 == null) return false;

            try
            {
                string json = JsonSerializer.Serialize(text);
                string script = $"window.__agentBridge && window.__agentBridge.insertText ? window.__agentBridge.insertText({json}) : false;";
                string res = await webView.CoreWebView2.ExecuteScriptAsync(script);
                App.Log($"[InsertTextToChat] Inserted text length={text.Length}, result: {res}");
                return res == "true";
            }
            catch (Exception ex)
            {
                App.Log($"[InsertTextToChat] Error: {ex.Message}");
                return false;
            }
        }

        private bool TryHandleFileDropClipboardPaste()
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    var dropList = Clipboard.GetFileDropList();
                    if (dropList != null && dropList.Count > 0)
                    {
                        var paths = new System.Collections.Generic.List<string>();
                        foreach (string? p in dropList)
                        {
                            if (!string.IsNullOrWhiteSpace(p)) paths.Add(p);
                        }
                        if (paths.Count > 0)
                        {
                            App.Log($"[Clipboard Paste] File drop detected ({paths.Count} items): {string.Join(", ", paths)}");
                            string formatted = FormatPathsForTerminal(paths);
                            _ = InsertTextToChatAsync(formatted);
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log($"[Clipboard Paste] Error checking clipboard: {ex.Message}");
            }
            return false;
        }

        private void MenuExit_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void MenuAbout_Click(object sender, RoutedEventArgs e)
        {
            MessageBox.Show("DeepSeek for Windows (Agent Closed-Loop Edition)\n版本: 1.0.7\n基于 .NET 8 + Microsoft Edge WebView2", "关于 DeepSeek", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void MenuGitHub_Click(object sender, RoutedEventArgs e)
        {
            Process.Start(new ProcessStartInfo("https://github.com/moxiuren/deepseek-agent-desktop") { UseShellExecute = true });
        }
    }
}
