using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Beutl.CefWorker.Interop;

namespace Beutl.CefWorker.Hosting;

/// <summary>What a page is opened with.</summary>
internal sealed record PageOptions(
    string RootDirectory,
    string EntryFile,
    int Width,
    int Height,
    float DeviceScaleFactor,
    string? VariablesJson,
    TimeSpan ReadyTimeout,
    TimeSpan FrameTimeout,
    bool SharedTextures = false);

/// <summary>What opening a page learned about it.</summary>
internal sealed record PageInfo(
    bool HasFrameContract,
    double? Duration,
    string? DeclarationsJson,
    IReadOnlyList<string> Warnings,
    double LoadMilliseconds,
    string? SharedTextureKind = null);

/// <summary>One rendered frame: the pixels were written to the buffer the caller handed in.</summary>
internal sealed record PageFrameResult(
    int PixelWidth,
    int PixelHeight,
    double SeekMilliseconds,
    double PaintMilliseconds,
    IReadOnlyList<string> Warnings,
    SharedTextureFrame? SharedTexture = null);

/// <summary>
/// One page in an off-screen browser: it is opened once, then asked for its frame at a time.
/// </summary>
/// <remarks>
/// <para>
/// A frame is the page's own doing: <c>window.__hf.seek(t)</c> puts it at <c>t</c>, the worker waits for fonts, images
/// and pending seeks, then sends the browser the begin frame that paints it. The browser paints no frame of its own
/// accord, so nothing of the page moves between requests.
/// </para>
/// <para>Everything here runs on the CEF thread; <see cref="CefMainThread"/> is the scheduler.</para>
/// </remarks>
internal sealed class PageSession : IPageEvents
{
    private const int PaintElementView = 0;

    // Seeks the page and waits for what the seek leaves pending. HyperFrames calls the same entry point without
    // waiting for a result; a page that returns a promise is waited for, and the runtime's own completion hook is too.
    private const string SeekScript = """
        (async function (t) {
          var failure = null;
          var hf = window.__hf;
          try {
            if (hf && typeof hf.seek === 'function') {
              var r = hf.seek(t);
              if (r && typeof r.then === 'function') await r;
            }
            if (typeof window.__hfWaitForSeekCompletion === 'function') await window.__hfWaitForSeekCompletion();
          } catch (e) { failure = String((e && e.stack) || e); }
          try { if (document.fonts && document.fonts.ready) await document.fonts.ready; } catch (e) { }
          var pending = [];
          var images = document.images || [];
          for (var i = 0; i < images.length; i++) {
            var img = images[i];
            if (!img.complete) {
              pending.push(new Promise(function (resolve) {
                img.addEventListener('load', resolve, { once: true });
                img.addEventListener('error', resolve, { once: true });
              }));
            } else if (img.decode) {
              pending.push(img.decode().catch(function () { }));
            }
          }
          var media = document.querySelectorAll('video,audio');
          for (var j = 0; j < media.length; j++) {
            var m = media[j];
            if (m.seeking) {
              pending.push(new Promise(function (resolve) { m.addEventListener('seeked', resolve, { once: true }); setTimeout(resolve, 2000); }));
            }
          }
          if (pending.length) await Promise.all(pending);
          return { failure: failure };
        })(
        """;

    private const string BarrierScript = "new Promise(function (resolve) { requestAnimationFrame(function () { requestAnimationFrame(function () { resolve(true); }); }); })";

    private const string ReadyScript = """
        (function () {
          if (typeof window.__hfStartupError === 'string') return { error: window.__hfStartupError };
          var hf = window.__hf;
          return { ready: !!(hf && typeof hf.seek === 'function' && hf.duration > 0), hasSeek: !!(hf && typeof hf.seek === 'function'),
                   duration: hf && typeof hf.duration === 'number' ? hf.duration : null,
                   complete: document.readyState === 'complete', url: location.href };
        })()
        """;

    private const string DeclarationsScript = """
        (function () {
          var found = [];
          // The document element matches the selector as well, and comes first.
          var nodes = [].slice.call(document.querySelectorAll('[data-composition-variables]'));
          for (var i = 0; i < nodes.length; i++) {
            var raw = nodes[i].getAttribute('data-composition-variables');
            if (raw) found.push(raw);
          }
          return found;
        })()
        """;

    // Takes away the peer connection from every document, before its own scripts run: its sockets go to the servers that its
    // own configuration names, past the request filter and the name rule, and nothing that is drawn needs one. It is a script
    // of its own, installed once, that does not depend on anything a page or a caller supplies.
    private const string IsolationScript = """
        (function () {
          ['RTCPeerConnection', 'webkitRTCPeerConnection'].forEach(function (name) {
            try { delete window[name]; } catch (e) { }
          });
        })();
        """;

    // Defines what a HyperFrames page reads before its own scripts run: the values of the variables, and a getVariables()
    // that merges them over the declared defaults, as HyperFrames' runtime does. A page that brings its own runtime replaces
    // the object; nothing here is known to the page by name. The values go in as the text of a JSON string that is parsed
    // in the page, so that they are data whatever they hold.
    private const string BootstrapTemplate = """
        (function () {
          Object.defineProperty(window, '__hfVariables', { value: JSON.parse(__VARIABLES__), writable: true, configurable: true, enumerable: false });
          if (!window.__hyperframes) {
            var getVariables = function () {
              var merged = {};
              var nodes = [].slice.call(document.querySelectorAll('[data-composition-variables]'));
              for (var i = 0; i < nodes.length; i++) {
                var raw = nodes[i].getAttribute('data-composition-variables');
                if (!raw) continue;
                var list;
                try { list = JSON.parse(raw); } catch (e) { continue; }
                if (!Array.isArray(list)) continue;
                for (var j = 0; j < list.length; j++) {
                  var entry = list[j];
                  if (entry && typeof entry === 'object' && typeof entry.id === 'string' && 'default' in entry) merged[entry.id] = entry.default;
                }
              }
              var overrides = window.__hfVariables;
              if (overrides && typeof overrides === 'object' && !Array.isArray(overrides)) Object.assign(merged, overrides);
              return merged;
            };
            Object.defineProperty(window, '__hyperframes', { value: { getVariables: getVariables }, writable: true, configurable: true, enumerable: false });
          }
        })();
        """;

    private static readonly bool s_trace = Environment.GetEnvironmentVariable("BEUTL_CEF_TRACE") == "1";

    // BEUTL_CEF_CHECK_REFS=1 makes a closing page wait until CEF has let go of its browser, and write whether it did. A reference that
    // a callback received and did not release keeps the browser for good, so this is how the tests tell that none was left.
    private static readonly bool s_checkReferences = Environment.GetEnvironmentVariable("BEUTL_CEF_CHECK_REFS") == "1";
    private static readonly Stopwatch s_clock = Stopwatch.StartNew();
    private readonly PageOptions _options;
    private readonly PageFiles _files;
    private readonly PageClient _client;
    private readonly DevToolsObserver _observer;
    private readonly Dictionary<int, TaskCompletionSource<JsonDocument>> _pending = [];
    private readonly PageWarnings _warnings = new();
    private unsafe cef_browser_t* _browser;
    private unsafe cef_browser_host_t* _host;
    private unsafe cef_registration_t* _registration;
    private int _messageId;
    private TaskCompletionSource? _created;
    private TaskCompletionSource? _closed;
    private TaskCompletionSource<bool>? _load;
    private TaskCompletionSource? _paint;
    private nint _target;
    private int _targetCapacity;
    private int _paintedWidth;
    private int _paintedHeight;
    // The frame the last paint left in a texture of the GPU instead of in the target; null when it is in the target.
    private SharedTextureFrame? _exported;
    private bool _requirePixels;
    // Set when making a texture failed once: the browser still draws on the GPU, and its frames are read into memory from then on.
    private bool _sharedTexturesFailed;
    private ISharedTextureExporter? _exporter;
    private string? _sharedTextureNote;
    private string? _loadedVariablesJson;
    private string? _bootstrapId;
    private string? _fault;
    private bool _closing;

    public PageSession(PageOptions options)
    {
        _options = options;
        _files = new PageFiles(options.RootDirectory, options.EntryFile);
        _client = new PageClient(this);
        _observer = new DevToolsObserver(this);
    }

    public PageFiles Files => _files;

    public cef_rect_t ViewRect => new() { x = 0, y = 0, width = _options.Width, height = _options.Height };

    public float DeviceScaleFactor => _options.DeviceScaleFactor;

    public int PixelWidth => (int)Math.Round(_options.Width * (double)_options.DeviceScaleFactor);

    public int PixelHeight => (int)Math.Round(_options.Height * (double)_options.DeviceScaleFactor);

    public bool IsFaulted => _fault is not null;

    // ---- opening and closing ----

    public async Task<PageInfo> OpenAsync(CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (!File.Exists(Path.Combine(_files.RootDirectory, _files.EntryFile.Replace('/', Path.DirectorySeparatorChar))))
        {
            throw new FileNotFoundException("The page's HTML file does not exist.", Path.Combine(_files.RootDirectory, _files.EntryFile));
        }

        _created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _load = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        CreateBrowser();
        await WaitAsync(_created.Task, ct, _options.ReadyTimeout, "the browser to be created");

        // The blank page the browser starts on loads first; wait it out so the load below is the page's own.
        if (BrowserIsLoading())
        {
            await WaitAsync(_load.Task, ct, _options.ReadyTimeout, "the blank page");
        }

        await CallAsync("Page.enable", "{}", ct);
        await CallAsync("Runtime.enable", "{}", ct);
        await AddScriptAsync(IsolationScript, ct);
        await InstallBootstrapAsync(_options.VariablesJson, ct);

        PageInfo info = await LoadAsync(ct);
        return info with { LoadMilliseconds = watch.Elapsed.TotalMilliseconds, SharedTextureKind = _exporter?.Kind };
    }

    private async Task<PageInfo> LoadAsync(CancellationToken ct)
    {
        _load = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await CallAsync("Page.navigate", $"{{\"url\":{JsonSerializer.Serialize(_files.EntryUrl)}}}", ct);
        bool loaded = await WaitAsync(_load.Task, ct, _options.ReadyTimeout, "the page to load");
        if (!loaded)
        {
            throw new InvalidOperationException($"The page could not be loaded: {_fault ?? "unknown error"}.");
        }

        return await WaitForFrameContractAsync(ct);
    }

    private async Task<PageInfo> WaitForFrameContractAsync(CancellationToken ct)
    {
        var warnings = new List<string>();
        var watch = Stopwatch.StartNew();
        // A page that defines the contract does so while it loads. One that has not by the time it has loaded and a
        // moment has passed does not define it at all; it is drawn as it is, with a warning.
        TimeSpan grace = TimeSpan.FromMilliseconds(Math.Min(1500, _options.ReadyTimeout.TotalMilliseconds));
        bool hasSeek = false;
        bool ready = false;
        double? duration = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            JsonElement state = await EvaluateAsync(ReadyScript, awaitPromise: false, ct);
            if (state.TryGetProperty("error", out JsonElement error))
            {
                throw new InvalidOperationException($"The page failed to start: {error.GetString()}");
            }

            hasSeek = state.TryGetProperty("hasSeek", out JsonElement hs) && hs.GetBoolean();
            duration = state.TryGetProperty("duration", out JsonElement du) && du.ValueKind == JsonValueKind.Number ? du.GetDouble() : null;
            ready = state.TryGetProperty("ready", out JsonElement rd) && rd.GetBoolean();
            if (ready)
            {
                break;
            }

            bool complete = state.TryGetProperty("complete", out JsonElement cp) && cp.GetBoolean()
                && state.TryGetProperty("url", out JsonElement url) && _files.IsPageUrl(url.GetString());
            TimeSpan limit = hasSeek ? _options.ReadyTimeout : grace;
            if (complete && watch.Elapsed >= limit)
            {
                warnings.Add(hasSeek
                    ? "window.__hf.duration did not become greater than 0; the page is drawn as it is."
                    : "The page does not define window.__hf; it is drawn as it is, without seeking.");
                break;
            }

            if (watch.Elapsed >= _options.ReadyTimeout)
            {
                warnings.Add("The page did not finish loading in time; it is drawn as it is.");
                break;
            }

            await Task.Delay(10, ct);
        }

        JsonElement declarations = await EvaluateAsync(DeclarationsScript, awaitPromise: false, ct);
        string? declarationsJson = declarations.ValueKind == JsonValueKind.Array && declarations.GetArrayLength() > 0
            ? declarations.GetRawText()
            : null;
        // Whether the page keeps the whole contract, a seek and a duration above zero, and not whether it has a seek: a page that
        // gave up waiting for its duration is drawn as it is, and says so.
        return new PageInfo(ready, duration, declarationsJson, warnings, 0);
    }

    public async Task CloseAsync()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        foreach (TaskCompletionSource<JsonDocument> waiter in _pending.Values)
        {
            waiter.TrySetException(new OperationCanceledException("The page was closed."));
        }

        _pending.Clear();
        _paint?.TrySetException(new OperationCanceledException("The page was closed."));
        if (BeginClose())
        {
            await Task.WhenAny(_closed!.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        }

        ReleaseHostObjects();
        if (s_checkReferences)
        {
            WorkerLog.Information($"browser released by CEF: {await WaitForSoleReferenceAsync()}");
        }

        ReleaseBrowser();

        _observer.Release();
        _client.ReleaseAll();
        _exporter?.Dispose();
        _exporter = null;
    }

    // CEF drops its own references to the browser some turns after it has closed; what is left then is ours, and what a callback kept.
    private async Task<bool> WaitForSoleReferenceAsync()
    {
        var waited = Stopwatch.StartNew();
        while (!HasSoleReference())
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(3))
            {
                return false;
            }

            await Task.Delay(20);
        }

        return true;
    }

    private unsafe bool HasSoleReference() => _browser == null || _browser->@base.has_one_ref(&_browser->@base) != 0;

    // ---- frames ----

    /// <summary>
    /// Draws the page at <paramref name="seconds"/> into <paramref name="destination"/>, whose size is
    /// <see cref="PixelWidth"/> × <see cref="PixelHeight"/> pixels of 4 bytes each.
    /// </summary>
    public async Task<PageFrameResult> RenderAsync(double seconds, string? variablesJson, nint destination, int capacity, CancellationToken ct)
        => await RenderAsync(seconds, variablesJson, destination, capacity, requirePixels: false, ct);

    /// <summary>
    /// Draws the page as above. Where the page hands its frames over as textures of the GPU, the result names the texture and
    /// <paramref name="destination"/> is left alone, unless <paramref name="requirePixels"/> asks for the pixels.
    /// </summary>
    public async Task<PageFrameResult> RenderAsync(
        double seconds, string? variablesJson, nint destination, int capacity, bool requirePixels, CancellationToken ct)
    {
        if (_fault is not null)
        {
            throw new InvalidOperationException($"The page is no longer usable: {_fault}");
        }

        int needed = checked(PixelWidth * PixelHeight * 4);
        if (capacity < needed)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), $"The frame needs {needed} bytes.");
        }

        _warnings.Clear();
        // The host has opened the texture of the last frame before it asks for this one, and has a reference of its own to it.
        _exporter?.ReleaseExported();
        // No variables in the request leaves the page as it is; an empty object sets every variable to its default.
        if (variablesJson is not null && !string.Equals(variablesJson, _loadedVariablesJson ?? "", StringComparison.Ordinal))
        {
            // A page reads its variables while it starts, so a new set starts it again.
            await ReloadAsync(variablesJson, ct);
        }

        var watch = Stopwatch.StartNew();
        string t = seconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        JsonElement seek = await EvaluateAsync(SeekScript + t + ")", awaitPromise: true, ct);
        if (seek.ValueKind == JsonValueKind.Object && seek.TryGetProperty("failure", out JsonElement failure) && failure.ValueKind == JsonValueKind.String)
        {
            _warnings.Add("seek threw: " + failure.GetString());
        }

        double seekMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        _target = destination;
        _targetCapacity = capacity;
        _paintedWidth = 0;
        _exported = null;
        _requirePixels = requirePixels;
        try
        {
            await PaintAsync(ct);
        }
        finally
        {
            _target = 0;
        }

        double paintMs = watch.Elapsed.TotalMilliseconds;
        return new PageFrameResult(_paintedWidth, _paintedHeight, seekMs, paintMs, _warnings.ToArray(), _exported);
    }

    private async Task ReloadAsync(string? variablesJson, CancellationToken ct)
    {
        await InstallBootstrapAsync(variablesJson, ct);
        await LoadAsync(ct);
    }

    // The script that runs in every document before its own scripts do. A set of values is one script; the one before it goes.
    private async Task InstallBootstrapAsync(string? variablesJson, CancellationToken ct)
    {
        // Built first: values that are not an object leave the page as it was.
        string source = BuildBootstrap(variablesJson);
        if (_bootstrapId is not null)
        {
            using JsonDocument removed = await CallAsync(
                "Page.removeScriptToEvaluateOnNewDocument", $"{{\"identifier\":{JsonSerializer.Serialize(_bootstrapId)}}}", ct);
        }

        _bootstrapId = await AddScriptAsync(source, ct);
        _loadedVariablesJson = variablesJson;
    }

    private async Task<string?> AddScriptAsync(string source, CancellationToken ct)
    {
        using JsonDocument added = await CallAsync(
            "Page.addScriptToEvaluateOnNewDocument", $"{{\"source\":{JsonSerializer.Serialize(source)}}}", ct);
        return added.RootElement.GetProperty("result").GetProperty("identifier").GetString();
    }

    /// <summary>The script that gives a page its variables; <paramref name="variablesJson"/> must be a JSON object, or empty.</summary>
    /// <exception cref="ArgumentException">The variables are not a JSON object.</exception>
    internal static string BuildBootstrap(string? variablesJson)
        => BootstrapTemplate.Replace("__VARIABLES__", JsonSerializer.Serialize(NormalizeVariables(variablesJson)), StringComparison.Ordinal);

    private static string NormalizeVariables(string? variablesJson)
    {
        if (string.IsNullOrWhiteSpace(variablesJson))
        {
            return "{}";
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(variablesJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.GetRawText()
                : throw new ArgumentException("The variables must be a JSON object.", nameof(variablesJson));
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("The variables are not valid JSON: " + ex.Message, nameof(variablesJson), ex);
        }
    }

    private async Task PaintAsync(CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        using CefMainThread.BusyScope busy = CefMainThread.Current!.Busy();

        // Nothing is waited for until the refresh below asks: the begin frames of the barrier draw frames that the refresh replaces, and
        // a frame that nobody waits for is lent and gone (it is not copied, and it is not kept).
        _paint = null;

        // The browser draws only when it is sent a begin frame, and a begin frame commits what the page changed and draws
        // it in one step. The page runs animation frames on those, so asking for two of them and waiting until the page
        // has run both says that whatever the seek changed is committed and drawn.
        Task<JsonElement> barrier = EvaluateAsync(BarrierScript, awaitPromise: true, ct);
        int turns = 0;
        while (!barrier.IsCompleted)
        {
            turns++;
            // A begin frame that is sent while the last one is unfinished is dropped, so this does not pile them up.
            RequestFrame();
            await Task.Yield();
            if (deadline.Elapsed >= _options.FrameTimeout)
            {
                throw new TimeoutException($"The page did not run an animation frame within {_options.FrameTimeout.TotalSeconds:0.#} seconds.");
            }
        }

        await barrier;
        if (s_trace)
        {
            WorkerLog.Information($"[{s_clock.Elapsed.TotalMilliseconds:0.0}] barrier done after {turns} turns, {deadline.Elapsed.TotalMilliseconds:0.0} ms");
        }

        // Now the frame that the browser holds is the page as the seek left it; asking for it again gives the pixels.
        while (true)
        {
            _paint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RequestRefresh();
            try
            {
                await WaitAsync(_paint.Task, ct, TimeSpan.FromMilliseconds(250), "a frame");
                return;
            }
            catch (TimeoutException) when (deadline.Elapsed < _options.FrameTimeout)
            {
                RequestFrame();
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"The page did not paint within {_options.FrameTimeout.TotalSeconds:0.#} seconds.");
            }
        }
    }

    // ---- DevTools ----

    private async Task<JsonElement> EvaluateAsync(string expression, bool awaitPromise, CancellationToken ct)
    {
        string parameters = $"{{\"expression\":{JsonSerializer.Serialize(expression)},\"awaitPromise\":{(awaitPromise ? "true" : "false")},\"returnByValue\":true}}";
        using JsonDocument document = await CallAsync("Runtime.evaluate", parameters, ct);
        JsonElement result = document.RootElement.GetProperty("result");
        if (result.TryGetProperty("exceptionDetails", out JsonElement details))
        {
            string text = details.TryGetProperty("exception", out JsonElement exception)
                && exception.TryGetProperty("description", out JsonElement description)
                    ? description.GetString() ?? "script error"
                    : details.GetProperty("text").GetString() ?? "script error";
            throw new InvalidOperationException(text);
        }

        return result.GetProperty("result").TryGetProperty("value", out JsonElement value) ? value.Clone() : default;
    }

    private async Task<JsonDocument> CallAsync(string method, string parametersJson, CancellationToken ct)
    {
        int id = ++_messageId;
        var waiter = new TaskCompletionSource<JsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        byte[] bytes = Encoding.UTF8.GetBytes($"{{\"id\":{id},\"method\":\"{method}\",\"params\":{parametersJson}}}");
        if (!SendDevToolsMessage(bytes))
        {
            _pending.Remove(id);
            throw new InvalidOperationException($"The DevTools message {method} could not be sent.");
        }

        using CefMainThread.BusyScope busy = CefMainThread.Current!.Busy();
        try
        {
            JsonDocument answer;
            try
            {
                answer = await WaitAsync(waiter.Task, ct, _options.FrameTimeout, method);
            }
            catch (TimeoutException ex)
            {
                // A page that does not answer in time is stuck (a script that never ends), and every later call would wait too.
                _fault = ex.Message;
                throw;
            }

            if (answer.RootElement.TryGetProperty("error", out JsonElement error))
            {
                string message = error.TryGetProperty("message", out JsonElement m) ? m.GetString() ?? "" : error.GetRawText();
                answer.Dispose();
                throw new InvalidOperationException($"{method}: {message}");
            }

            return answer;
        }
        finally
        {
            _pending.Remove(id);
        }
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken ct, TimeSpan timeout, string what)
    {
        await WaitAsync((Task)task, ct, timeout, what);
        return await task;
    }

    private static async Task WaitAsync(Task task, CancellationToken ct, TimeSpan timeout, string what)
    {
        if (task.IsCompleted)
        {
            await task;
            return;
        }

        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task delay = Task.Delay(timeout, delayCancellation.Token);
        Task finished = await Task.WhenAny(task, delay);
        if (finished != task)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"Timed out waiting for {what}.");
        }

        delayCancellation.Cancel();
        await task;
    }

    // ---- the calls into CEF; kept apart because an async method cannot hold a pointer ----

    private unsafe void CreateBrowser()
    {
        // Frames as textures of the GPU, where the host wants them and this system has a way to share them. Without a way CEF is not
        // told to make them, so every frame comes to OnPaint, as it always did.
        if (_options.SharedTextures)
        {
            _exporter = SharedTextureExporters.TryCreate(out _sharedTextureNote);
            if (_exporter is null)
            {
                WorkerLog.Information("Frames are not shared as textures: " + _sharedTextureNote);
            }
        }

        void* windowInfo = PlatformArguments.CreateOffscreenWindowInfo(_options.Width, _options.Height, _exporter is not null);
        var settings = default(cef_browser_settings_t);
        settings.size = (nuint)sizeof(cef_browser_settings_t);
        // Transparent where the page paints nothing: windowless browsers paint on a clear background when this is 0.
        settings.background_color = 0;
        settings.windowless_frame_rate = 60;
        settings.javascript_access_clipboard = 2; // STATE_DISABLED
        settings.javascript_dom_paste = 2;
        using var blank = new ScopedCefString("about:blank");

        try
        {
            _browser = CefLibrary.cef_browser_host_create_browser_sync(windowInfo, _client.Share(), blank.Pointer, &settings, null, null);
        }
        finally
        {
            NativeMemory.Free(windowInfo);
        }

        if (_browser == null)
        {
            throw new InvalidOperationException("CEF could not create a browser.");
        }

        _host = _browser->get_host(_browser);
        _registration = _host->add_dev_tools_message_observer(_host, _observer.Share());
    }

    private unsafe bool BrowserIsLoading() => _browser != null && _browser->is_loading(_browser) != 0;

    private unsafe bool BeginClose()
    {
        if (_browser == null || _host == null)
        {
            return false;
        }

        _closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host->close_browser(_host, 1);
        return true;
    }

    // The observer's registration and the host are other views of the browser, and hold references to it as well.
    private unsafe void ReleaseHostObjects()
    {
        if (_registration != null)
        {
            CefObjects.Release(_registration);
            _registration = null;
        }

        if (_host != null)
        {
            CefObjects.Release(_host);
            _host = null;
        }
    }

    private unsafe void ReleaseBrowser()
    {
        if (_browser != null)
        {
            CefObjects.Release(_browser);
            _browser = null;
        }
    }

    private unsafe void RequestFrame()
    {
        _host->send_external_begin_frame(_host);
    }

    // Asks the browser for the frame it holds again; the paint comes back without a begin frame.
    private unsafe void RequestRefresh()
    {
        if (s_trace)
        {
            WorkerLog.Information($"[{s_clock.Elapsed.TotalMilliseconds:0.0}] refresh");
        }

        _host->invalidate(_host, PaintElementView);
    }

    private unsafe bool SendDevToolsMessage(byte[] bytes)
    {
        if (_host == null)
        {
            return false;
        }

        fixed (byte* pointer = bytes)
        {
            return _host->send_dev_tools_message(_host, pointer, (nuint)bytes.Length) != 0;
        }
    }

    // ---- events from CEF, on the CEF thread ----

    unsafe void IPageEvents.OnPaint(int type, void* buffer, int width, int height)
    {
        if (s_trace)
        {
            WorkerLog.Information($"[{s_clock.Elapsed.TotalMilliseconds:0.0}] OnPaint {width}x{height} target={(_target != 0)} waiting={(_paint is { Task.IsCompleted: false })}");
        }

        if (_target == 0 || _paint is null)
        {
            return;
        }

        long bytes = (long)width * height * 4;
        if (bytes > _targetCapacity)
        {
            _paint.TrySetException(new InvalidOperationException($"The page painted {width}x{height}, which does not fit the frame."));
            return;
        }

        Buffer.MemoryCopy(buffer, (void*)_target, _targetCapacity, bytes);
        _paintedWidth = width;
        _paintedHeight = height;
        _paint.TrySetResult();
    }

    unsafe void IPageEvents.OnAcceleratedPaint(int type, void* info)
    {
        if (s_trace)
        {
            WorkerLog.Information($"[{s_clock.Elapsed.TotalMilliseconds:0.0}] OnAcceleratedPaint target={(_target != 0)} waiting={(_paint is { Task.IsCompleted: false })}");
        }

        // The frames that come while nobody waits (the begin frames of the barrier, a repeat of the one that was taken, an extra one at the
        // start) are lent and gone: nothing to keep, and copying them would make a texture each for nothing.
        if (_target == 0 || _paint is not { Task.IsCompleted: false } || _exporter is not { } exporter)
        {
            return;
        }

        // A frame that is kept is copied here, inside the callback: the texture goes back to CEF's pool when this returns.
        if (!_requirePixels && !_sharedTexturesFailed)
        {
            if (exporter.TryExport(info, out SharedTextureFrame frame, out string? failure))
            {
                _exported = frame;
                _paintedWidth = frame.Width;
                _paintedHeight = frame.Height;
                _paint.TrySetResult();
                return;
            }

            // The page goes on with pixels: this frame is read into the target below, and so are the ones after it.
            _sharedTexturesFailed = true;
            WorkerLog.Warning("A frame could not be shared as a texture; the page's frames are read into memory instead: " + failure);
            _warnings.Add("shared textures are off for this page: " + failure);
        }

        if (exporter.TryReadPixels(info, (void*)_target, _targetCapacity, out int width, out int height, out string? reason))
        {
            // These pixels are the frame: a texture that an earlier paint of this render named is not.
            _exported = null;
            _paintedWidth = width;
            _paintedHeight = height;
            _paint.TrySetResult();
        }
        else
        {
            // Neither a texture nor pixels could be had from CEF's frame, so the next page is not opened for textures at all.
            SharedTextureExporters.MarkUnusable(reason ?? "CEF's frame could not be read.");
            _paint.TrySetException(new InvalidOperationException("The frame could not be read: " + reason));
        }
    }

    unsafe void IPageEvents.OnAfterCreated(cef_browser_t* browser) => _created?.TrySetResult();

    void IPageEvents.OnBeforeClose() => _closed?.TrySetResult();

    void IPageEvents.OnLoadingStateChange(bool isLoading)
    {
        if (!isLoading)
        {
            _load?.TrySetResult(true);
        }
    }

    void IPageEvents.OnLoadError(bool isMainFrame, int errorCode, string? errorText, string? failedUrl)
    {
        if (!isMainFrame)
        {
            // A frame of the page that was refused or did not load is the page's matter, and a warning.
            _warnings.Add($"a frame did not load: {errorText} for {failedUrl}");
            return;
        }

        // -3 is a navigation that another one replaced; anything else means the page did not arrive.
        if (errorCode != -3)
        {
            _fault = $"{errorText} ({errorCode}) for {failedUrl}";
            _load?.TrySetResult(false);
        }
    }

    void IPageEvents.OnConsoleMessage(int level, string? message, string? source, int line)
    {
        // CEF's log severities: 3 is a warning, 4 an error.
        if (level >= 4 && message is not null)
        {
            _warnings.Add("console: " + message);
        }
    }

    void IPageEvents.OnRenderProcessTerminated(int status, int errorCode, string? errorText)
    {
        _fault = $"The page's process ended ({status}): {errorText}";
        foreach (TaskCompletionSource<JsonDocument> waiter in _pending.Values)
        {
            waiter.TrySetException(new InvalidOperationException(_fault));
        }

        _paint?.TrySetException(new InvalidOperationException(_fault));
        _load?.TrySetResult(false);
    }

    void IPageEvents.OnDevToolsMessage(ReadOnlySpan<byte> message)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(message.ToArray());
        }
        catch (JsonException)
        {
            return;
        }

        if (document.RootElement.TryGetProperty("id", out JsonElement id) && id.TryGetInt32(out int number)
            && _pending.TryGetValue(number, out TaskCompletionSource<JsonDocument>? waiter))
        {
            waiter.TrySetResult(document);
            return;
        }

        document.Dispose();
    }

    // On the IO thread of CEF for a request, on its main thread for a navigation; the list takes its own lock.
    void IPageEvents.OnBlockedRequest(string? url) => _warnings.Add("blocked request: " + url);
}
