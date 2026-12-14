using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corewright.Core;
using Microsoft.Win32;
using static Corewright.Dashboard.Win32;

namespace Corewright.Dashboard;

internal sealed record Placement(int X, int Y, int Width, int Height, bool Maximized);
internal sealed record ThemeFileData(string scheme);
internal sealed record ChannelFile(string channel);
internal sealed record DescribeResponse(string description);
internal sealed record WindowStateMsg(string type, bool maximized, bool active);
internal sealed record WindowPrefsMsg(string type, bool openOnStart, bool closeToTray, bool minimizeToTray);
internal sealed record AutostartMsg(string type, bool enabled, bool available, string? note);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Placement))]
[JsonSerializable(typeof(ThemeFileData))]
[JsonSerializable(typeof(ChannelFile))]
[JsonSerializable(typeof(DescribeResponse))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(WindowStateMsg))]
[JsonSerializable(typeof(WindowPrefsMsg))]
[JsonSerializable(typeof(AutostartMsg))]
[JsonSerializable(typeof(DashboardUpdater.Status))]
[JsonSerializable(typeof(DashboardUpdater.Cache))]
internal sealed partial class DashboardJson : JsonSerializerContext;

/// <summary>
/// Pure Win32 NativeAOT host for Corewright's WebView2 dashboard.
/// Starts in ~10 ms (no .NET CLR/WinForms/GDI+ startup), creates the themed window immediately,
/// boots WebView2 with lean Chromium options in parallel with loopback API prefetching and disk-cached
/// process icons/descriptions, and suspends on minimize / exits cleanly on close (0 MB when closed).
/// </summary>
internal static class Program
{
    public const string ShowEvent = @"Local\Corewright.Dashboard.Show";
    public const string ExitEvent = @"Local\Corewright.Dashboard.Exit";

    private const uint WM_POST_ACTION = WM_APP + 1;
    private const uint WM_HOST_RESOURCE_DONE = WM_APP + 2;
    private const string HostName = "corewright.host";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Corewright";
    private const string BrowserArgs =
        "--disable-background-networking --disable-component-update --disable-sync --disable-default-apps " +
        "--disable-features=msWebOOUI,msPdfOOUI,Translate,OptimizationHints,MediaRouter";

    private static readonly string PlacementFile = Path.Combine(AppPaths.UserDataDirectory, "dashboard-window.json");
    private static readonly string ThemeFile = Path.Combine(AppPaths.UserDataDirectory, "dashboard-theme.json");

    // Dev/benchmark startup timing (active only when COREWRIGHT_PERF_LOG is set).
    private static readonly long LaunchQpc = long.TryParse(Environment.GetEnvironmentVariable("COREWRIGHT_LAUNCH_QPC"), out long q) ? q : Stopwatch.GetTimestamp();
    private static readonly string? PerfLogPath = Environment.GetEnvironmentVariable("COREWRIGHT_PERF_LOG");
    private static readonly List<string> PerfLines = [];

    private static void Mark(string name)
    {
        if (PerfLogPath is null) return;
        double ms = (Stopwatch.GetTimestamp() - LaunchQpc) * 1000.0 / Stopwatch.Frequency;
        lock (PerfLines) PerfLines.Add($"{ms:F1}ms {name}");
    }

    private static void FlushPerf()
    {
        if (PerfLogPath is null) return;
        lock (PerfLines) File.WriteAllLines(PerfLogPath, PerfLines);
    }

    // Window & WebView2 state (UI thread owned).
    private static nint _hwnd;
    private static nint _bgBrush;
    private static uint _dpi = 96;
    private static string _scheme = "system";
    private static bool _dark;
    private static bool _wvVisible = true;
    private static volatile bool _closed;

    private static nint _wvEnv;
    private static nint _wvCtrl;
    private static nint _wvCtrl2;
    private static nint _wv;
    private static nint _wv3;
    private static nint _wv13;
    private static nint _wv19;
    private static WebView2Native.EnvOptionsCom? _envOptions;
    private static nint _envHandler, _ctrlHandler, _msgHandler, _navHandler, _resHandler;

    private static HostResources? _resources;
    private static readonly Lock UpdaterLock = new();
    private static Task<DashboardUpdater>? _updaterTask;
    private static EventWaitHandle? _exitEvent;
    private static readonly ConcurrentQueue<Action> UiQueue = new();
    private static Task<PrefetchResult>? _prefetchTask;
    private static readonly HttpClient PrefetchHttp = new() { Timeout = TimeSpan.FromMilliseconds(900) };

    private sealed record PrefetchResult(
        EndpointInfo? Endpoint,
        string? StatusJson,
        string? SystemJson,
        string? TopologyJson,
        string? DevicesJson,
        Dictionary<string, string>? TopDescriptions);

    [STAThread]
    private static unsafe int Main()
    {
        Mark("main_enter");
        string suffix = Environment.GetEnvironmentVariable("COREWRIGHT_INSTANCE_SUFFIX") ?? "";
        using var single = new Mutex(true, @"Local\Corewright.Dashboard" + suffix, out bool created);
        if (!created)
        {
            if (EventWaitHandle.TryOpenExisting(ShowEvent + suffix, out var showExisting))
                using (showExisting) showExisting.Set();
            return 0;
        }

        _ = OleInitialize(0);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent + suffix);
        using var exit = ExitEventForSetup(ExitEvent + suffix);
        _exitEvent = exit;

        _scheme = LoadScheme();
        _dark = IsDarkTheme();
        _bgBrush = CreateSolidBrush(_dark ? 0x00191919u : 0x00E9E9E9u);

        // Start Chromium environment creation & loopback API prefetch IMMEDIATELY before window creation
        // so WebView2 boots in parallel with Win32 window registration, icon load, and placement (~15 ms head start).
        StartWebView2Env();
        Mark("wv2_env_started");

        // Register and create the themed borderless window immediately so the user sees instant response.
        nint hInst = GetModuleHandleW(null);
        nint icon = LoadAppIcon();
        fixed (char* cls = "CorewrightDashboard")
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                style = CS_HREDRAW | CS_VREDRAW,
                lpfnWndProc = &WndProc,
                hInstance = hInst,
                hIcon = icon,
                hIconSm = icon,
                hCursor = LoadCursorW(0, 32512 /* IDC_ARROW */),
                hbrBackground = 0, // WM_ERASEBKGND always paints _bgBrush so ApplyTheme can safely replace it
                lpszClassName = cls,
            };
            RegisterClassExW(&wc);
        }

        var (bounds, startMax) = ComputeInitialPlacement();
        _hwnd = CreateWindowExW(0, "CorewrightDashboard", "Corewright",
            WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
            bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            0, 0, hInst, 0);
        if (_hwnd == 0) return 1;

        _dpi = GetDpiForWindow(_hwnd);
        if (_dpi == 0) _dpi = 96;
        ApplyWindowTheme();
        SetWindowPos(_hwnd, 0, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
        ShowWindow(_hwnd, startMax ? SW_SHOWMAXIMIZED : SW_SHOWNORMAL);
        UpdateWindow(_hwnd);
        Mark("window_shown");

        _resources = new HostResources(_hwnd, WM_HOST_RESOURCE_DONE);
        _prefetchTask = Task.Run(PrefetchAsync);
        if (suffix.Length == 0) TrayGuard.Watch(() => _closed);

        // If WebView2 environment already completed while we created the window, create the controller now!
        if (_wvEnv != 0 && _ctrlHandler == 0) CreateControllerNow();

        // Defer automatic daily update check so startup pays zero disk/registry/TLS cost.
        _ = Task.Delay(3000).ContinueWith(_ =>
        {
            if (!_closed) PostUi(() => _ = OnUpdateMessageAsync("update-check", automatic: true));
        }, TaskScheduler.Default);

        // Native message loop waiting on both window messages and Show/Exit kernel events (zero ThreadPool waits).
        nint* waitHandles = stackalloc nint[2];
        waitHandles[0] = show.SafeWaitHandle.DangerousGetHandle();
        waitHandles[1] = exit.SafeWaitHandle.DangerousGetHandle();

        MSG msg;
        bool exitPosted = false;
        while (!_closed)
        {
            while (PeekMessageW(&msg, 0, 0, 0, PM_REMOVE))
            {
                if (msg.message == 0x0012 /* WM_QUIT */) { _closed = true; break; }
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
            if (_closed) break;

            uint waitCount = exitPosted ? 1u : 2u;
            uint r = MsgWaitForMultipleObjects(waitCount, waitHandles, false, INFINITE, QS_ALLINPUT);
            if (r == 0xFFFFFFFFu) break; // WAIT_FAILED
            if (r == WAIT_OBJECT_0) BringToFront();
            else if (r == WAIT_OBJECT_0 + 1 && !exitPosted)
            {
                exitPosted = true;
                PostMessageW(_hwnd, WM_CLOSE, 0, 0);
            }
        }

        Cleanup();
        FlushPerf();
        OleUninitialize();
        return 0;
    }

    private static void PostUi(Action action)
    {
        if (_closed || _hwnd == 0) return;
        UiQueue.Enqueue(action);
        PostMessageW(_hwnd, WM_POST_ACTION, 0, 0);
    }

    // ---- WebView2 initialization & parallel boot -----------------------------------------------

    private static void StartWebView2Env()
    {
        string userData = Path.Combine(AppPaths.UserDataDirectory, "WebView2");
        _envOptions = new WebView2Native.EnvOptionsCom(BrowserArgs);
        WebView2Native.ComHandler.OnEnvCompleted = OnEnvCompleted;
        WebView2Native.ComHandler.OnCtrlCompleted = OnCtrlCompleted;
        WebView2Native.ComHandler.OnWebMessage = OnWebMessage;
        WebView2Native.ComHandler.OnNavCompleted = OnNavCompleted;
        WebView2Native.ComHandler.OnWebResource = OnWebResource;

        _envHandler = WebView2Native.ComHandler.CreateIntPtr(WebView2Native.IID_EnvCompleted, 1);
        int hr = WebView2Native.CreateCoreWebView2EnvironmentWithOptions(null, userData, _envOptions.Pointer, _envHandler);
        if (hr != WebView2Native.S_OK)
        {
            _ = WebView2Native.CreateCoreWebView2EnvironmentWithOptions(null, userData, 0, _envHandler);
        }
    }

    private static void OnEnvCompleted(int hr, nint env)
    {
        if (_closed || hr != WebView2Native.S_OK || env == 0) return;
        Mark("wv2_env_ready");
        _wvEnv = env;
        WebView2Native.AddRef(_wvEnv);
        if (_hwnd != 0 && _ctrlHandler == 0) CreateControllerNow();
    }

    private static void CreateControllerNow()
    {
        _ctrlHandler = WebView2Native.ComHandler.CreateIntPtr(WebView2Native.IID_CtrlCompleted, 2);
        WebView2Native.Env_CreateController(_wvEnv, _hwnd, _ctrlHandler);
    }

    private static void OnCtrlCompleted(int hr, nint ctrl)
    {
        if (_closed || hr != WebView2Native.S_OK || ctrl == 0) return;
        Mark("wv2_ctrl_ready");
        _wvCtrl = ctrl;
        WebView2Native.AddRef(_wvCtrl);
        WebView2Native.QueryInterface(_wvCtrl, WebView2Native.IID_Controller2, out _wvCtrl2);

        if (WebView2Native.Ctrl_GetCoreWebView2(_wvCtrl, out _wv) != WebView2Native.S_OK || _wv == 0) return;
        WebView2Native.QueryInterface(_wv, WebView2Native.IID_WebView2_3, out _wv3);
        WebView2Native.QueryInterface(_wv, WebView2Native.IID_WebView2_13, out _wv13);
        WebView2Native.QueryInterface(_wv, WebView2Native.IID_WebView2_19, out _wv19);

        // Configure settings synchronously before first navigation.
        if (WebView2Native.Wv_GetSettings(_wv, out nint settings) == WebView2Native.S_OK && settings != 0)
        {
            WebView2Native.Settings_PutIsStatusBarEnabled(settings, false);
            WebView2Native.Settings_PutIsZoomControlEnabled(settings, false);
#if !DEBUG
            WebView2Native.Settings_PutAreDevToolsEnabled(settings, false);
            WebView2Native.Settings_PutAreDefaultContextMenusEnabled(settings, false);
#endif
            if (WebView2Native.QueryInterface(settings, WebView2Native.IID_Settings9, out nint s9) == WebView2Native.S_OK && s9 != 0)
            {
                WebView2Native.Settings9_PutIsNonClientRegionSupportEnabled(s9, true);
                WebView2Native.Release(s9);
            }
            WebView2Native.Release(settings);
        }

        ApplyWebViewTheme();
        UpdateWebViewBounds();
        WebView2Native.Ctrl_PutIsVisible(_wvCtrl, true);

        _msgHandler = WebView2Native.ComHandler.CreatePtrPtr(WebView2Native.IID_WebMessageHandler, 3);
        WebView2Native.Wv_AddWebMessageReceived(_wv, _msgHandler, out _);
        _navHandler = WebView2Native.ComHandler.CreatePtrPtr(WebView2Native.IID_NavCompletedHandler, 4);
        WebView2Native.Wv_AddNavigationCompleted(_wv, _navHandler, out _);
        WebView2Native.Wv_AddWebResourceRequestedFilter(_wv, $"https://{HostName}/*", WebView2Native.ResourceContextAll);
        _resHandler = WebView2Native.ComHandler.CreatePtrPtr(WebView2Native.IID_WebResourceHandler, 5);
        WebView2Native.Wv_AddWebResourceRequested(_wv, _resHandler, out _);

        Mark("wv2_core_ready");
        NavigateWithPrefetch();
    }

    private static void NavigateWithPrefetch()
    {
        // Prefetch started ~150-250 ms ago in parallel with Chromium boot, so it's almost always already done!
        PrefetchResult? pre = null;
        if (_prefetchTask is { IsCompletedSuccessfully: true })
            pre = _prefetchTask.Result;
        else if (_prefetchTask is not null && _prefetchTask.Wait(150))
            pre = _prefetchTask.Result;

        var ep = pre?.Endpoint ?? EndpointInfo.TryReadAny();
        if (ep is null)
        {
            ShowMessage("Connecting to the Corewright service…", "This takes a few seconds after Windows starts or after an update.");
            _ = WaitForServiceAsync();
            return;
        }

        InjectAndNavigate(ep, pre);
    }

    private static async Task WaitForServiceAsync()
    {
        EndpointInfo? ep = null;
        for (int i = 0; i < 60 && ep is null && !_closed; i++)
        {
            await Task.Delay(1000);
            ep = EndpointInfo.TryReadAny();
        }
        if (_closed) return;
        if (ep is null)
        {
            PostUi(() => ShowMessage("The Corewright service is not running", NotRunningHelp()));
            return;
        }
        var pre = await FetchInitialDataAsync(ep);
        PostUi(() => InjectAndNavigate(ep, pre));
    }

    private static void InjectAndNavigate(EndpointInfo ep, PrefetchResult? pre)
    {
        if (_closed || _wv == 0) return;

        // Build window.__COREWRIGHT__ with token, theme, window state, and prefetched live API JSON.
        var sb = new StringBuilder(4096);
        sb.Append("window.__COREWRIGHT__={\"token\":");
        sb.Append(JsonSerializer.Serialize(ep.Token, DashboardJson.Default.String));
        sb.Append(",\"accent\":[");
        var accent = AccentPalette();
        for (int i = 0; i < accent.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(accent[i]).Append('"');
        }
        sb.Append("],\"scheme\":\"").Append(_scheme).Append("\",\"host\":\"dashboard\"");
        if (PerfLogPath is not null) sb.Append(",\"perf\":true");
        sb.Append(",\"window\":{\"maximized\":");
        sb.Append(IsZoomed(_hwnd) ? "true" : "false");
        sb.Append(",\"active\":");
        sb.Append(GetActiveWindow() == _hwnd ? "true" : "false");
        sb.Append("}};");
        // Isolate prefetched API payloads in a separate try/catch so a malformed response can never break window.__COREWRIGHT__.token.
        if (pre is not null && (pre.SystemJson is not null || pre.StatusJson is not null))
        {
            sb.Append("try{window.__COREWRIGHT__.initial={\"at\":").Append(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (pre.StatusJson is not null) sb.Append(",\"status\":").Append(pre.StatusJson);
            if (pre.SystemJson is not null) sb.Append(",\"system\":").Append(pre.SystemJson);
            if (pre.TopologyJson is not null) sb.Append(",\"topology\":").Append(pre.TopologyJson);
            if (pre.DevicesJson is not null) sb.Append(",\"devices\":").Append(pre.DevicesJson);
            if (pre.TopDescriptions is { Count: > 0 })
            {
                sb.Append(",\"descriptions\":");
                sb.Append(JsonSerializer.Serialize(pre.TopDescriptions, DashboardJson.Default.DictionaryStringString));
            }
            sb.Append("};}catch{}");
        }

        // Fire-and-forget AddScriptToExecuteOnDocumentCreated (handler = 0): WebView2 queues it FIFO
        // ahead of the immediately following Navigate(), saving a ~35 ms COM IPC roundtrip!
        WebView2Native.Wv_AddScriptToExecuteOnDocumentCreated(_wv, sb.ToString(), 0);
        Mark("wv2_script_queued");

        string url = Environment.GetEnvironmentVariable("COREWRIGHT_UI_URL") is { Length: > 0 } dev ? dev : ep.Url + "/";
        WebView2Native.Wv_Navigate(_wv, url);
        Mark("wv2_navigate_called");
    }

    private static async Task<PrefetchResult> PrefetchAsync()
    {
        _resources?.LoadDiskCache();
        var ep = EndpointInfo.TryReadAny();
        if (ep is null) return new(null, null, null, null, null, null);
        return await FetchInitialDataAsync(ep);
    }

    private static async Task<PrefetchResult> FetchInitialDataAsync(EndpointInfo ep)
    {
        var tStatus = GetJsonAsync(ep, "/api/v1/status");
        var tSystem = GetJsonAsync(ep, "/api/v1/system");
        var tTopo = GetJsonAsync(ep, "/api/v1/topology");
        var tDev = GetJsonAsync(ep, "/api/v1/devices?history=&includeHidden=false");
        var tProcs = GetJsonAsync(ep, "/api/v1/processes");
        await Task.WhenAll(tStatus, tSystem, tTopo, tDev, tProcs);

        // Pre-resolve file descriptions for the top 8 CPU processes right here on the background thread
        // (hits disk cache in < 0.1 ms, zero UI-thread stalls!).
        Dictionary<string, string>? topDesc = null;
        if (tProcs.Result is { } procsJson && _resources is not null)
        {
            var topPaths = ExtractTopProcessPaths(procsJson, 8);
            if (topPaths.Count > 0) topDesc = _resources.DescribeManyBackground(topPaths);
        }
        return new(ep, tStatus.Result, tSystem.Result, tTopo.Result, tDev.Result, topDesc);
    }

    private static async Task<string?> GetJsonAsync(EndpointInfo ep, string path)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ep.Url + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.Token);
            using var res = await PrefetchHttp.SendAsync(req);
            if (!res.IsSuccessStatusCode) return null;
            if (res.Content.Headers.ContentType?.MediaType is not { } mt || !mt.Contains("json", StringComparison.OrdinalIgnoreCase))
                return null;
            string text = (await res.Content.ReadAsStringAsync()).Trim();
            return text.Length >= 2 && (text[0] == '{' || text[0] == '[') ? text : null;
        }
        catch { return null; }
    }

    private static List<string> ExtractTopProcessPaths(string procsJson, int count)
    {
        var list = new List<(double cpu, string path)>(32);
        try
        {
            using var doc = JsonDocument.Parse(procsJson);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.TryGetProperty("pid", out var pidEl) && pidEl.GetInt32() == 0) continue;
                if (!el.TryGetProperty("path", out var pathEl) || pathEl.ValueKind != JsonValueKind.String) continue;
                string? path = pathEl.GetString();
                if (string.IsNullOrEmpty(path)) continue;
                double cpu = el.TryGetProperty("cpu", out var cpuEl) ? cpuEl.GetDouble() : 0;
                list.Add((cpu, path));
            }
            list.Sort((a, b) => b.cpu.CompareTo(a.cpu));
            var outPaths = new List<string>(count);
            for (int i = 0; i < list.Count && outPaths.Count < count; i++)
                if (!outPaths.Contains(list[i].path, StringComparer.OrdinalIgnoreCase)) outPaths.Add(list[i].path);
            return outPaths;
        }
        catch { return []; }
    }

    // ---- WebView2 event callbacks (UI thread) --------------------------------------------------

    private static void OnNavCompleted(nint sender, nint args)
    {
        Mark("wv2_nav_completed");
        PostWindowState();
    }

    private static void OnWebResource(nint sender, nint args)
    {
        if (_wvEnv == 0 || _resources is null) return;
        string? uri = WebView2Native.ResArgs_GetUri(args);
        if (uri is not null) _resources.HandleRequest(_wvEnv, args, uri);
    }

    private static void OnWebMessage(nint sender, nint args)
    {
        string? json = WebView2Native.MsgArgs_GetWebMessageAsJson(args);
        if (json is null) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "minimize":
                    ShowWindow(_hwnd, SW_SHOWMINIMIZED);
                    break;
                case "maximize":
                    ShowWindow(_hwnd, IsZoomed(_hwnd) ? SW_RESTORE : SW_SHOWMAXIMIZED);
                    break;
                case "close":
                    PostMessageW(_hwnd, WM_CLOSE, 0, 0);
                    break;
                case "autostart-get":
                    PostAutostart();
                    break;
                case "autostart-set":
                    SetAutostart(root.TryGetProperty("enabled", out var en) && en.GetBoolean());
                    PostAutostart();
                    break;
                case "window-prefs-get":
                    PostWindowPrefs();
                    break;
                case "window-prefs-set":
                    if (root.TryGetProperty("openOnStart", out var oos)) WindowPreferences.OpenOnStart = oos.GetBoolean();
                    if (root.TryGetProperty("closeToTray", out var ctt)) WindowPreferences.CloseToTray = ctt.GetBoolean();
                    if (root.TryGetProperty("minimizeToTray", out var mtt)) WindowPreferences.MinimizeToTray = mtt.GetBoolean();
                    PostWindowPrefs();
                    break;
                case "theme-set":
                    if (root.TryGetProperty("scheme", out var sch) && sch.GetString() is { } scheme) SetScheme(scheme);
                    break;
                case "reveal":
                    if (root.TryGetProperty("path", out var pathEl) && pathEl.GetString() is { } path && File.Exists(path))
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false })?.Dispose();
                    break;
                case "update-status":
                case "update-check":
                case "update-install":
                case "update-channel":
                    string? src = WebView2Native.MsgArgs_GetSource(args);
                    if (src is not null && Uri.TryCreate(src, UriKind.Absolute, out var source) && source.IsLoopback)
                    {
                        bool auto = root.TryGetProperty("automatic", out var a) && a.ValueKind == JsonValueKind.True;
                        string? ch = root.TryGetProperty("channel", out var c) ? c.GetString() : null;
                        _ = OnUpdateMessageAsync(type, auto, ch);
                    }
                    break;
                case "perf":
                    if (root.TryGetProperty("mark", out var mk) && mk.GetString() is { } mark)
                    {
                        Mark("ui_" + mark);
                        if (mark == "overview_painted" && Environment.GetEnvironmentVariable("COREWRIGHT_PERF_AUTOCLOSE") == "1")
                            _ = Task.Delay(250).ContinueWith(_ => PostMessageW(_hwnd, WM_CLOSE, 0, 0));
                    }
                    break;
            }
        }
        catch (JsonException) { }
    }

    private static async Task OnUpdateMessageAsync(string action, bool automatic, string? channel = null)
    {
        if (_closed) return;
        Task<DashboardUpdater> task;
        lock (UpdaterLock)
        {
            _updaterTask ??= Task.Run(() => new DashboardUpdater(state =>
            {
                string msg = JsonSerializer.Serialize(state, DashboardJson.Default.Status);
                PostUi(() => { if (_wv != 0) WebView2Native.Wv_PostWebMessageAsJson(_wv, msg); });
            }));
            task = _updaterTask;
        }
        var updater = await task;
        if (_closed) { updater.Dispose(); return; }
        await updater.HandleAsync(action, automatic, channel);
    }

    // ---- Win32 Window Procedure ----------------------------------------------------------------

    private static int ResizeBand => IsZoomed(_hwnd) ? 0 : 1;
    private static int ResizeGrip => IsZoomed(_hwnd) ? 0 : Math.Max(5, (int)_dpi * 6 / 96);

    [UnmanagedCallersOnly]
    private static unsafe nint WndProc(nint hwnd, uint msg, nint w, nint l)
    {
        switch (msg)
        {
            case WM_POST_ACTION:
                while (UiQueue.TryDequeue(out var act)) act();
                return 0;

            case WM_HOST_RESOURCE_DONE:
                _resources?.DrainCompleted(_wvEnv);
                return 0;

            case WM_NCCALCSIZE when w != 0:
            {
                var rect = (RECT*)l;
                int top = rect->Top;
                DefWindowProcW(hwnd, msg, w, l);
                rect->Top = top;
                if (IsZoomed(hwnd))
                    rect->Top += GetSystemMetricsForDpi(SM_CYSIZEFRAME, _dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, _dpi);
                return 0;
            }

            case WM_NCHITTEST:
            {
                nint res = DefWindowProcW(hwnd, msg, w, l);
                if (res == HTCLIENT && !IsZoomed(hwnd))
                {
                    var pt = new POINT { X = (short)(l & 0xFFFF), Y = (short)((l >> 16) & 0xFFFF) };
                    ScreenToClient(hwnd, ref pt);
                    if (pt.Y < ResizeGrip) return HTTOP;
                }
                return res;
            }

            case WM_GETMINMAXINFO:
            {
                var mmi = (MINMAXINFO*)l;
                mmi->MinTrackSize.X = (int)(900 * (_dpi / 96.0));
                mmi->MinTrackSize.Y = (int)(600 * (_dpi / 96.0));
                return 0;
            }

            case WM_ERASEBKGND:
            {
                if (GetClientRect(hwnd, out var rc)) FillRect(w, ref rc, _bgBrush);
                return 1;
            }

            case WM_DPICHANGED:
            {
                _dpi = (uint)(w & 0xFFFF);
                var suggested = (RECT*)l;
                SetWindowPos(hwnd, 0, suggested->Left, suggested->Top, suggested->Width, suggested->Height, SWP_NOZORDER);
                UpdateWebViewBounds();
                return 0;
            }

            case WM_MOVE:
                if (_wvCtrl != 0) WebView2Native.Ctrl_NotifyParentWindowPositionChanged(_wvCtrl);
                return 0;

            case WM_SIZE:
            {
                int state = (int)w;
                if (state == SIZE_MINIMIZED)
                {
                    if (IsWindowVisible(hwnd) && WindowPreferences.MinimizeToTray) ShowWindow(hwnd, SW_HIDE);
                    SuspendWebView();
                }
                else
                {
                    ResumeWebView();
                    UpdateWebViewBounds();
                }
                PostWindowState();
                return 0;
            }

            case WM_ACTIVATE:
                PostWindowState();
                if ((w & 0xFFFF) != WA_INACTIVE && _wvCtrl != 0 && _wvVisible)
                    WebView2Native.Ctrl_MoveFocus(_wvCtrl, WebView2Native.MoveFocusProgrammatic);
                return 0;

            case WM_SETTINGCHANGE:
            case WM_THEMECHANGED:
                ApplyTheme();
                return 0;

            case WM_CLOSE:
                SavePlacement();
                if (!WindowPreferences.CloseToTray && _exitEvent is not null && !_exitEvent.WaitOne(0))
                    TrayGuard.ExitAll();
                DestroyWindow(hwnd);
                return 0;

            case WM_DESTROY:
                _closed = true;
                PostQuitMessage(0);
                return 0;
        }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    private static void BringToFront()
    {
        if (!IsWindowVisible(_hwnd)) ShowWindow(_hwnd, SW_SHOW);
        if (IsIconic(_hwnd)) ShowWindow(_hwnd, SW_RESTORE);
        ResumeWebView();
        SetForegroundWindow(_hwnd);
        PostWindowState();
    }

    private static void UpdateWebViewBounds()
    {
        if (_wvCtrl == 0 || !GetClientRect(_hwnd, out var rc)) return;
        rc.Top = ResizeBand;
        if (rc.Bottom < rc.Top) rc.Bottom = rc.Top;
        WebView2Native.Ctrl_PutBounds(_wvCtrl, rc);
    }

    private static void SuspendWebView()
    {
        if (_wvCtrl == 0 || !_wvVisible) return;
        _wvVisible = false;
        WebView2Native.Ctrl_PutIsVisible(_wvCtrl, false);
        if (_wv19 != 0) WebView2Native.Wv19_PutMemoryUsageTargetLevel(_wv19, WebView2Native.MemoryUsageLow);
        if (_wv3 != 0) WebView2Native.Wv3_TrySuspend(_wv3, 0);
    }

    private static void ResumeWebView()
    {
        if (_wvCtrl == 0 || _wvVisible) return;
        _wvVisible = true;
        if (_wv19 != 0) WebView2Native.Wv19_PutMemoryUsageTargetLevel(_wv19, WebView2Native.MemoryUsageNormal);
        if (_wv3 != 0) WebView2Native.Wv3_Resume(_wv3);
        WebView2Native.Ctrl_PutIsVisible(_wvCtrl, true);
    }

    // ---- Theme & Messaging ---------------------------------------------------------------------

    private static string LoadScheme()
    {
        try
        {
            if (File.Exists(ThemeFile) && JsonDocument.Parse(File.ReadAllText(ThemeFile)).RootElement.TryGetProperty("scheme", out var s)
                && s.GetString() is "light" or "dark" or "system")
                return s.GetString()!;
        }
        catch { }
        return "system";
    }

    private static void SetScheme(string scheme)
    {
        if (scheme is not ("system" or "light" or "dark")) return;
        _scheme = scheme;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ThemeFile)!);
            File.WriteAllText(ThemeFile, JsonSerializer.Serialize(new ThemeFileData(scheme), DashboardJson.Default.ThemeFileData));
        }
        catch { }
        ApplyTheme();
    }

    private static bool IsSystemDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int v && v == 0;

    private static bool IsDarkTheme() => _scheme switch { "light" => false, "dark" => true, _ => IsSystemDark() };

    private static void ApplyTheme()
    {
        _dark = IsDarkTheme();
        var oldBrush = _bgBrush;
        _bgBrush = CreateSolidBrush(_dark ? 0x00191919u : 0x00E9E9E9u);
        if (oldBrush != 0) DeleteObject(oldBrush);
        ApplyWindowTheme();
        ApplyWebViewTheme();
        if (_hwnd != 0) InvalidateRect(_hwnd, 0, true);
    }

    private static void ApplyWindowTheme()
    {
        if (_hwnd == 0) return;
        int on = _dark ? 1 : 0;
        DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, 4);
    }

    private static void ApplyWebViewTheme()
    {
        if (_wvCtrl2 != 0)
        {
            byte v = _dark ? (byte)0x19 : (byte)0xE9;
            WebView2Native.Ctrl2_PutDefaultBackgroundColor(_wvCtrl2, new() { A = 255, R = v, G = v, B = v });
        }
        if (_wv13 != 0 && WebView2Native.Wv13_GetProfile(_wv13, out nint profile) == WebView2Native.S_OK && profile != 0)
        {
            int pref = _scheme switch
            {
                "light" => WebView2Native.PreferredColorSchemeLight,
                "dark" => WebView2Native.PreferredColorSchemeDark,
                _ => WebView2Native.PreferredColorSchemeAuto,
            };
            WebView2Native.Profile_PutPreferredColorScheme(profile, pref);
            WebView2Native.Release(profile);
        }
    }

    private static void PostWindowState()
    {
        if (_wv == 0) return;
        string json = JsonSerializer.Serialize(new WindowStateMsg("window", IsZoomed(_hwnd), GetActiveWindow() == _hwnd), DashboardJson.Default.WindowStateMsg);
        WebView2Native.Wv_PostWebMessageAsJson(_wv, json);
    }

    private static void PostWindowPrefs()
    {
        if (_wv == 0) return;
        string json = JsonSerializer.Serialize(
            new WindowPrefsMsg("window-prefs", WindowPreferences.OpenOnStart, WindowPreferences.CloseToTray, WindowPreferences.MinimizeToTray),
            DashboardJson.Default.WindowPrefsMsg);
        WebView2Native.Wv_PostWebMessageAsJson(_wv, json);
    }

    private static void PostAutostart()
    {
        if (_wv == 0) return;
        string? tray = TrayPath();
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        bool enabled = key?.GetValue(RunValue) is string v && v.Length > 0;
        string json = JsonSerializer.Serialize(
            new AutostartMsg("autostart", enabled, tray is not null, tray is null ? "Only available in an installed or published Corewright (start.bat or the installer)." : null),
            DashboardJson.Default.AutostartMsg);
        WebView2Native.Wv_PostWebMessageAsJson(_wv, json);
    }

    private static string? TrayPath()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Corewright.Tray.exe");
        return File.Exists(path) ? path : null;
    }

    private static void SetAutostart(bool enabled)
    {
        string? tray = TrayPath();
        if (tray is null) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(RunValue, $"\"{tray}\"");
        else key.DeleteValue(RunValue, throwOnMissingValue: false);
        StartupPreferences.RememberDecision();
    }

    private static string[] AccentPalette()
    {
        if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette", null)
            is not byte[] { Length: >= 28 } p)
            return [];
        var list = new string[7];
        for (int i = 0; i < 7; i++) list[i] = $"#{p[i * 4]:X2}{p[i * 4 + 1]:X2}{p[i * 4 + 2]:X2}";
        return list;
    }

    // ---- Placement & Monitor Helpers -----------------------------------------------------------

    private static RECT _probeRect;
    private static bool _probeIntersects;

    [UnmanagedCallersOnly]
    private static unsafe int OnMonitorEnum(nint hMon, nint hdc, RECT* clip, nint data)
    {
        var mi = new MONITORINFO { Size = (uint)sizeof(MONITORINFO) };
        if (GetMonitorInfoW(hMon, &mi) && mi.Work.IntersectsWith(_probeRect))
        {
            _probeIntersects = true;
            return 0;
        }
        return 1;
    }

    private static unsafe (RECT Bounds, bool Maximized) ComputeInitialPlacement()
    {
        uint dpi = GetDpiForSystem();
        if (dpi == 0) dpi = 96;
        int Scale(int v) => (int)(v * (dpi / 96.0));
        int minW = Scale(900), minH = Scale(600);

        try
        {
            if (File.Exists(PlacementFile) &&
                JsonSerializer.Deserialize(File.ReadAllText(PlacementFile), DashboardJson.Default.Placement) is { } p)
            {
                _probeRect = new RECT { Left = p.X + 40, Top = p.Y, Right = p.X + p.Width - 40, Bottom = p.Y + 40 };
                _probeIntersects = false;
                EnumDisplayMonitors(0, 0, &OnMonitorEnum, 0);
                if (_probeIntersects)
                {
                    int w = Math.Max(p.Width, minW), h = Math.Max(p.Height, minH);
                    return (new RECT { Left = p.X, Top = p.Y, Right = p.X + w, Bottom = p.Y + h }, p.Maximized);
                }
            }
        }
        catch { }

        GetCursorPos(out var pt);
        var mi = new MONITORINFO { Size = (uint)sizeof(MONITORINFO) };
        nint mon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        RECT work = GetMonitorInfoW(mon, &mi) ? mi.Work : new RECT { Right = 1920, Bottom = 1080 };
        int dw = Math.Clamp((int)(work.Width * 0.70), Math.Min(Scale(1100), work.Width), Scale(1600));
        int dh = Math.Clamp((int)(work.Height * 0.78), Math.Min(Scale(720), work.Height), Scale(1000));
        int x = work.Left + (work.Width - dw) / 2;
        int y = work.Top + (work.Height - dh) / 2;
        return (new RECT { Left = x, Top = y, Right = x + dw, Bottom = y + dh }, false);
    }

    private static unsafe void SavePlacement()
    {
        try
        {
            var wp = new WINDOWPLACEMENT { Length = (uint)sizeof(WINDOWPLACEMENT) };
            if (!GetWindowPlacement(_hwnd, ref wp)) return;
            var r = wp.NormalPosition;
            bool max = IsZoomed(_hwnd);
            if (!max && !IsIconic(_hwnd) && GetWindowRect(_hwnd, out var cur)) r = cur;
            Directory.CreateDirectory(Path.GetDirectoryName(PlacementFile)!);
            File.WriteAllText(PlacementFile, JsonSerializer.Serialize(new Placement(r.Left, r.Top, r.Width, r.Height, max), DashboardJson.Default.Placement));
        }
        catch { }
    }

    private static nint LoadAppIcon()
    {
        string iconPath = Path.Combine(AppContext.BaseDirectory, "corewright.ico");
        return File.Exists(iconPath) ? LoadImageW(0, iconPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE) : 0;
    }

    private static unsafe EventWaitHandle ExitEventForSetup(string name)
    {
        string? user = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        if (user is not null &&
            ConvertStringSecurityDescriptorToSecurityDescriptorW($"D:(A;;GA;;;{user})(A;;GA;;;SY)(A;;0x100002;;;BA)", 1, out nint sd, 0))
        {
            try
            {
                var sa = new SECURITY_ATTRIBUTES { Length = sizeof(SECURITY_ATTRIBUTES), Descriptor = sd };
                nint handle = CreateEventW(ref sa, true, false, name);
                if (handle != 0)
                    return new EventWaitHandle(false, EventResetMode.ManualReset) { SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(handle, true) };
            }
            finally { LocalFree(sd); }
        }
        return new EventWaitHandle(false, EventResetMode.ManualReset, name);
    }

    private static string NotRunningHelp()
    {
        bool installed = File.Exists(Path.Combine(AppContext.BaseDirectory, "install-manifest.txt"));
        string help = installed
            ? "Corewright's Windows service did not start. Restart the PC, or open Services (services.msc), select “Corewright” and choose Start. If that fails, run the Corewright setup again to repair the installation; your settings and rules are kept."
            : "Start it with start.bat, then reopen this window.";
        try
        {
            var file = new FileInfo(Path.Combine(AppPaths.ServiceDataDirectory, "update-last-error.txt"));
            if (file is { Exists: true, Length: < 4096 } && file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1))
                help += " The last update reported: " + File.ReadAllText(file.FullName).Trim();
        }
        catch { }
        return help;
    }

    private static void ShowMessage(string title, string text)
    {
        if (_wv == 0) return;
        string Html(string s) => System.Net.WebUtility.HtmlEncode(s);
        WebView2Native.Wv_NavigateToString(_wv,
            $"<html><body style='margin:0;background:{(_dark ? "#191919" : "#e9e9e9")};color:{(_dark ? "#fff" : "#1a1a1a")};" +
            "font:14px \"Segoe UI Variable Text\",\"Segoe UI\"'>" +
            "<div style='app-region:drag;height:40px;display:flex;justify-content:flex-end'>" +
            "<button onclick=\"chrome.webview.postMessage({type:'close'})\" style='app-region:no-drag;width:46px;border:0;" +
            "background:none;color:inherit;font-family:\"Segoe Fluent Icons\";font-size:10px'>&#xE8BB;</button></div>" +
            $"<div style='padding:24px 40px;max-width:70ch'><h2 style='font-weight:600'>{Html(title)}</h2>" +
            $"<p style='line-height:1.5'>{Html(text)}</p></div></body></html>");
    }

    private static void Cleanup()
    {
        if (_updaterTask is { IsCompletedSuccessfully: true } ut) ut.Result.Dispose();
        if (_wvCtrl != 0) WebView2Native.Ctrl_Close(_wvCtrl);
        // Drain any already-completed host resource deferrals on the UI thread before disposing resources.
        _resources?.DrainCompleted(0);
        _resources?.Dispose();
        WebView2Native.Release(_wv19);
        WebView2Native.Release(_wv13);
        WebView2Native.Release(_wv3);
        WebView2Native.Release(_wv);
        WebView2Native.Release(_wvCtrl2);
        WebView2Native.Release(_wvCtrl);
        WebView2Native.Release(_wvEnv);
        WebView2Native.Release(_envHandler);
        WebView2Native.Release(_ctrlHandler);
        WebView2Native.Release(_msgHandler);
        WebView2Native.Release(_navHandler);
        WebView2Native.Release(_resHandler);
        if (_envOptions is not null) WebView2Native.Release(_envOptions.Pointer);
        if (_bgBrush != 0) DeleteObject(_bgBrush);
    }
}
