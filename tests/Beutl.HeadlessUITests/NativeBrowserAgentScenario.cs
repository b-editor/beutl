using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Platform;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Browser;
using Beutl.AgentToolkit.Common;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Beutl.HeadlessUITests;

// The browser tools against the system's own web view: the page script must read, click, type and evaluate in
// each engine, and each engine hands its answer back in its own form.
internal static partial class NativeBrowserFrameTestHost
{
    private const string AgentPage = """
        <!doctype html><html><head><meta charset="utf-8"><title>Sound shop</title>
        <meta http-equiv="Content-Security-Policy" content="script-src 'unsafe-inline'">
        <style>body{margin:0;font:14px sans-serif} #tall{height:3000px}</style></head><body>
        <nav aria-label="Main"><a id="next" href="/next">Next page</a></nav>
        <main>
        <h1>Free sound effects</h1>
        <p>雨の音 and <b>royalty free</b> sounds.</p>
        <form onsubmit="window.submitted=(window.submitted||0)+1; return false;">
          <label for="q">Search sounds</label> <input id="q" type="search" placeholder="e.g. rain">
          <input id="pw" type="password" aria-label="Password">
          <button>Search</button>
        </form>
        <button id="dl" onclick="window.downloads=(window.downloads||0)+1">Download rain</button>
        <div id="menu" onmouseenter="document.getElementById('sub').hidden=!document.getElementById('sub').hidden">Formats<div id="sub" hidden>Lossless only</div></div>
        <button id="del" onclick="window.deleted = confirm('Delete rain?')">Delete</button>
        <button id="later" onclick="setTimeout(() => { document.getElementById('status').textContent = 'Results ready'; }, 600)">Load results</button>
        <div id="status"></div>
        <input id="trap" aria-label="Trap" onkeydown="document.getElementById('pw').focus()">
        <iframe id="frame" src="/frame"></iframe>
        <p id="long"></p>
        <script>document.getElementById('long').textContent = 'start ' + '雨😀'.repeat(900) + ' end';</script>
        <div id="tall">tall</div>
        </main>
        <script>window.addEventListener('load', () => window.invokeCSharpAction('ready'));</script>
        </body></html>
        """;

    private static async Task CheckAgentToolsAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () => Results.Content(AgentPage, "text/html"));
        server.MapGet("/frame", () => Results.Content(
            "<!doctype html><button onclick=\"confirm('Frame?')\">In frame</button><input aria-label='Frame field'>", "text/html"));
        server.MapGet("/next", () => Results.Content(
            "<!doctype html><title>Second page</title><h1>Second page</h1>"
            + "<script>window.addEventListener('load', () => window.invokeCSharpAction('ready'));</script>", "text/html"));
        await server.StartAsync(token);
        var page = new Uri(server.Urls.Single() + "/");

        var browser = new NativeWebView();
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), page);
        using var view = new WebBrowserTabView(uri =>
        {
            browser.Source = uri;
            return browser;
        }, () => (true, null, false))
        { DataContext = vm };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.WebMessageReceived += (_, e) =>
        {
            if (e.Body == "ready") ready.TrySetResult();
        };
        browser.EnvironmentRequested += (_, e) =>
        {
            if (e is AppleWKWebViewEnvironmentRequestedEventArgs apple) apple.NonPersistentDataStore = true;
        };
        window.Content = view;
        await ready.Task.WaitAsync(token);

        // The user's answer is the headless tests' subject; here agents are allowed up front.
        BrowserAgentPermissions.Allow(vm.Profile, always: false);
        var tools = new BrowserTools(new TabDriver(vm));

        BrowserReadPageResponse outline = Value(await tools.BrowserReadPage(cancellationToken: token));
        Console.WriteLine(outline.Content);
        Assert.Multiple(() =>
        {
            Assert.That(outline.Page.Title, Is.EqualTo("Sound shop"));
            Assert.That(outline.Content, Does.Contain("heading \"Free sound effects\""));
            Assert.That(outline.Content, Does.Contain("link \"Next page\""));
            // Text outside ASCII survives the engine's own encoding of the answer.
            Assert.That(outline.Content, Does.Contain("text \"雨の音 and royalty free sounds.\""));
            Assert.That(outline.Viewport.PageHeight, Is.GreaterThan(3000));
        });
        string search = Regex.Match(outline.Content, @"searchbox ""Search sounds"" \[(e\w+)\]").Groups[1].Value;
        string password = Regex.Match(outline.Content, @"textbox ""Password"" \[(e\w+)\]").Groups[1].Value;
        Assert.That(search, Is.Not.Empty);
        Assert.That(password, Is.Not.Empty);

        BrowserTypeResponse typed = Value(await tools.BrowserType("heavy rain", @ref: search, pressEnter: true, cancellationToken: token));
        Assert.Multiple(() =>
        {
            Assert.That(typed.Value, Is.EqualTo("heavy rain"));
            Assert.That(typed.EnterAction, Is.EqualTo("submit"));
        });
        Assert.That(Value(await tools.BrowserEvaluate("[window.submitted, document.getElementById('q').value]", cancellationToken: token)).Result,
            Is.EqualTo("[1,\"heavy rain\"]"));
        Assert.That((await tools.BrowserType("secret", @ref: password, cancellationToken: token)).Error?.Code,
            Is.EqualTo(ErrorCode.ValidationRejected));

        BrowserFindResponse found = Value(await tools.BrowserFind(query: "download", cancellationToken: token));
        Assert.That(found.Matches.Select(match => match.Element), Has.Some.StartsWith("button \"Download rain\""));
        Value(await tools.BrowserClick(@ref: found.Matches[0].Ref, cancellationToken: token));
        Assert.That(Value(await tools.BrowserEvaluate("window.downloads", cancellationToken: token)).Result, Is.EqualTo("1"));

        // Statements run as a function body, with await, even though the page forbids eval.
        BrowserEvaluateResponse awaited = Value(await tools.BrowserEvaluate(
            "await new Promise(done => setTimeout(done, 20));\nconst values = [1, 2];\nreturn values;", cancellationToken: token));
        Assert.That(awaited.Result, Is.EqualTo("[1,2]"));
        Assert.That(Value(await tools.BrowserEvaluate("(() => { throw new TypeError('boom') })()", cancellationToken: token)).Exception,
            Does.Contain("boom"));
        Assert.That((await tools.BrowserEvaluate("return (", cancellationToken: token)).Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        // A script whose answer was lost has run, and does not run again.
        Assert.That(Value(await new BrowserTools(new TabDriver(vm, losesFirstAnswer: true)).BrowserEvaluate(
            "window.ran = (window.ran || 0) + 1", cancellationToken: token)).Result, Is.EqualTo("1"));
        Assert.That(Value(await tools.BrowserEvaluate("window.ran", cancellationToken: token)).Result, Is.EqualTo("1"));

        // What a script shows on hover appears, and is read after it.
        string menu = Value(await tools.BrowserFind(selector: "#menu", cancellationToken: token)).Matches.Single().Ref;
        Assert.That(outline.Content, Does.Not.Contain("Lossless only"));
        Value(await tools.BrowserHover(@ref: menu, cancellationToken: token));
        Assert.That(Value(await tools.BrowserReadPage(@ref: menu, cancellationToken: token)).Content, Does.Contain("Lossless only"));

        // The pointer is already there, so what it opened on entering stays open.
        Value(await tools.BrowserHover(@ref: menu, cancellationToken: token));
        Assert.That(Value(await tools.BrowserReadPage(@ref: menu, cancellationToken: token)).Content, Does.Contain("Lossless only"));

        // A key whose handler moves the focus to the password field types nothing there.
        string trap = Value(await tools.BrowserFind(selector: "#trap", cancellationToken: token)).Matches.Single().Ref;
        Assert.That((await tools.BrowserPressKey("x", @ref: trap, cancellationToken: token)).Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        Assert.That(Value(await tools.BrowserEvaluate("document.getElementById('pw').value", cancellationToken: token)).Result, Is.EqualTo("\"\""));

        // A confirm the page opens does not hold the page up: it is cancelled, unless the agent chose OK beforehand.
        string delete = Value(await tools.BrowserFind(selector: "#del", cancellationToken: token)).Matches.Single().Ref;
        Assert.That(Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs,
            Is.EqualTo(new[] { new BrowserDialog("confirm", "Delete rain?", false) }));
        Value(await tools.BrowserHandleDialog(true, message: "Delete rain?", cancellationToken: token));
        Assert.That(Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs,
            Is.EqualTo(new[] { new BrowserDialog("confirm", "Delete rain?", true) }));

        // The chosen answer is for the next action alone. An action that opens no dialog uses it up, and one
        // chosen for another message does not apply, so neither says OK to this confirm.
        Value(await tools.BrowserHandleDialog(true, cancellationToken: token));
        Value(await tools.BrowserHover(@ref: menu, cancellationToken: token));
        Assert.That(Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs!.Single().Accepted, Is.False);
        Value(await tools.BrowserHandleDialog(true, message: "Delete everything?", cancellationToken: token));
        Assert.That(Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs!.Single().Accepted, Is.False);
        Value(await tools.BrowserHandleDialog(true, cancellationToken: token));
        Value(await tools.BrowserClick(@ref: delete, cancellationToken: token));
        Assert.That(Value(await tools.BrowserEvaluate("window.deleted", cancellationToken: token)).Result, Is.EqualTo("true"));

        // A frame has its own confirm, which is answered as the page's own is.
        BrowserMatch inner = Value(await tools.BrowserFind(query: "In frame", cancellationToken: token)).Matches[0];
        Assert.That(Value(await tools.BrowserClick(@ref: inner.Ref, cancellationToken: token)).Dialogs,
            Is.EqualTo(new[] { new BrowserDialog("confirm", "Frame?", false) }));

        // The focus can be in the frame, where text without a ref then goes.
        BrowserMatch field = Value(await tools.BrowserFind(query: "Frame field", cancellationToken: token)).Matches[0];
        Value(await tools.BrowserClick(@ref: field.Ref, cancellationToken: token));
        BrowserTypeResponse framed = Value(await tools.BrowserType("in the frame", cancellationToken: token));
        Assert.That(framed.Value, Is.EqualTo("in the frame"));
        Assert.That(framed.Element, Does.Contain(field.Ref));

        // A paragraph longer than a part goes on in the next one, with nothing left out and no character cut in half.
        var article = new System.Text.StringBuilder();
        int? cursor = 0;
        while (cursor is { } from)
        {
            BrowserReadPageResponse part = Value(await tools.BrowserReadPage(
                mode: "text", cursor: from, maxChars: 1000, cancellationToken: token));
            Assert.That(part.Content.Length, Is.LessThanOrEqualTo(1000));
            article.Append(part.Content);
            cursor = part.NextCursor;
        }
        Assert.That(article.ToString(), Does.Contain("start " + string.Concat(Enumerable.Repeat("雨😀", 900)) + " end"));

        // Content that arrives later is waited for, and a wait for what never comes ends in time.
        string later = Value(await tools.BrowserFind(selector: "#later", cancellationToken: token)).Matches.Single().Ref;
        Value(await tools.BrowserClick(@ref: later, cancellationToken: token));
        BrowserWaitResponse waited = Value(await tools.BrowserWaitFor(text: "results READY", seconds: 10, cancellationToken: token));
        Assert.Multiple(() =>
        {
            Assert.That(waited.Satisfied, Is.True);
            Assert.That(waited.Matched, Is.EqualTo("text"));
        });
        Assert.That(Value(await tools.BrowserWaitFor(text: "never shown", seconds: 0.5, cancellationToken: token)).Satisfied, Is.False);

        BrowserScrollResponse scrolled = Value(await tools.BrowserScroll(to: "bottom", cancellationToken: token));
        Assert.Multiple(() =>
        {
            Assert.That(scrolled.Moved, Is.True);
            Assert.That(scrolled.ScrollTop, Is.EqualTo(scrolled.MaxScrollTop).Within(1));
        });

        // A click that leaves the page is waited for, and its refs end with the page.
        string next = Value(await tools.BrowserFind(selector: "#next", cancellationToken: token)).Matches.Single().Ref;
        BrowserClickResponse clicked = Value(await tools.BrowserClick(@ref: next, cancellationToken: token));
        Assert.Multiple(() =>
        {
            Assert.That(clicked.Page.Url, Is.EqualTo(new Uri(page, "/next").AbsoluteUri));
            Assert.That(clicked.Page.IsLoading, Is.False);
        });
        Assert.That(Value(await tools.BrowserReadPage(mode: "text", cancellationToken: token)).Content, Is.EqualTo("# Second page"));
        Assert.That((await tools.BrowserClick(@ref: next, cancellationToken: token)).Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));

        BrowserNavigateResponse back = Value(await tools.BrowserNavigate(action: "back", cancellationToken: token));
        Assert.That(back.Page.Url, Is.EqualTo(page.AbsoluteUri));
        Assert.That(Value(await tools.BrowserReadPage(mode: "interactive", cancellationToken: token)).Content,
            Does.Contain("button \"Download rain\""));

        // Evaluated code is source of its script. Code that closes the function it is put in would reach the top of
        // the script, where a function it declares replaces a global of the page. Such code is never sent.
        const string escaping = "1);},\"x\");function fetch(){window.escaped=true}window.escaped=true;(async function(){return (1";
        Assert.That((await tools.BrowserEvaluate(escaping, cancellationToken: token)).Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        Assert.That(
            Value(await tools.BrowserEvaluate(
                "[String(window.escaped), String(window.fetch).includes('[native code]'), String(window.Error).includes('[native code]')]",
                cancellationToken: token)).Result,
            Is.EqualTo("[\"undefined\",true,true]"));
        Console.WriteLine("The browser tools read, typed, clicked, evaluated and navigated in the system web view.");
    }

    // A tab the agent uses behind another one: its web view is made without ever being shown, and its page stays
    // awake and keeps its state while the user switches tabs.
    private static async Task CheckAgentInBackgroundAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        int requests = 0;
        server.MapGet("/", () =>
        {
            Interlocked.Increment(ref requests);
            return Results.Content("""
                <!doctype html><title>Behind</title><body>
                <button id="b" onclick="window.clicks=(window.clicks||0)+1">Press</button>
                <script>window.frames_=0;(function f(){window.frames_++;requestAnimationFrame(f);})();</script></body>
                """, "text/html");
        });
        await server.StartAsync(token);
        var page = new Uri(server.Urls.Single() + "/");

        var tab = new ContentControl { Content = new TextBlock { Text = "Agent" } };
        window.Content = tab;
        // A page counts as hidden while other windows cover its own.
        window.Topmost = true;
        var editor = new BrowserEditorContext();
        using var vm = new WebBrowserTabViewModel(editor, WebBrowserTabViewModel.BlankPage);
        using var view = CreateAgentView(vm);
        BrowserAgentPermissions.Allow(vm.Profile, always: false);
        using var background = new Beutl.Views.BackgroundToolContent(view, () => window);
        var tools = new BrowserTools(new TabDriver(vm));

        BrowserNavigateResponse opened = Value(await tools.BrowserNavigate(url: page.AbsoluteUri, cancellationToken: token));
        Assert.That(opened.Page.IsLoading, Is.False);
        Assert.That(background.IsParked, Is.True);
        await CheckAwakeAsync("never shown");
        string button = Value(await tools.BrowserFind(selector: "#b", cancellationToken: token)).Matches.Single().Ref;
        Value(await tools.BrowserClick(@ref: button, cancellationToken: token));

        // The user looks at the tab, as ToolTabContent shows it, and goes back.
        ((ContentControl)view.Parent!).Content = null;
        tab.Content = view;
        await Task.Delay(500, token);
        Assert.That(background.IsParked, Is.False);
        await CheckAwakeAsync("shown");
        tab.Content = new TextBlock { Text = "Agent" };
        await Task.Delay(500, token);
        Assert.That(background.IsParked, Is.True);
        await CheckAwakeAsync("behind again");

        // It is the same page throughout: the ref still names the button, and the count goes on.
        Value(await tools.BrowserClick(@ref: button, cancellationToken: token));
        Assert.That(Value(await tools.BrowserEvaluate("window.clicks", cancellationToken: token)).Result, Is.EqualTo("2"));
        Assert.That(requests, Is.EqualTo(1));

        // A tab a page opened behind loads when it is first used. Sent elsewhere at once, it can still go back to the
        // page it was opened for.
        IToolContext? openedTab = null;
        editor.OnOpenToolTab = tool =>
        {
            openedTab = tool;
            return true;
        };
        Assert.That(vm.TryOpenNewTab(new Uri(page, "/?popup"), page), Is.True);
        using var popup = (WebBrowserTabViewModel)openedTab!;
        using var popupView = CreateAgentView(popup);
        using var popupBackground = new Beutl.Views.BackgroundToolContent(popupView, () => window);
        var popupTools = new BrowserTools(new TabDriver(popup));
        Value(await popupTools.BrowserNavigate(url: new Uri(page, "/?next").AbsoluteUri, cancellationToken: token));
        BrowserNavigateResponse back = Value(await popupTools.BrowserNavigate(action: "back", cancellationToken: token));
        Assert.That(back.Page.Url, Is.EqualTo(new Uri(page, "/?popup").AbsoluteUri));
        Console.WriteLine("The browser tools operated a tab behind another one.");

        async Task CheckAwakeAsync(string place)
        {
            string state = Value(await tools.BrowserEvaluate(
                "const from = window.frames_; await new Promise(done => setTimeout(done, 1000)); return [document.visibilityState, window.frames_ - from, innerWidth];",
                cancellationToken: token)).Result!;
            Console.WriteLine(place + ": " + state);
            using var values = System.Text.Json.JsonDocument.Parse(state);
            Assert.That(values.RootElement[0].GetString(), Is.EqualTo("visible"), place);
            Assert.That(values.RootElement[1].GetInt32(), Is.GreaterThan(5), place);
            Assert.That(values.RootElement[2].GetInt32(), Is.GreaterThan(300), place);
        }
    }

    // The files a page offers in each way the engines tell apart, saved without the question.
    private static async Task CheckAgentDownloadsAsync(Window window, CancellationToken token)
    {
        byte[] file = [.. "RIFF"u8, .. new byte[2044]];
        await using var other = WebApplication.CreateSlimBuilder().Build();
        other.Urls.Add("http://127.0.0.1:0");
        var referrers = new Dictionary<string, string>();
        other.MapGet("/{name}", (string name, HttpRequest request) =>
        {
            lock (referrers) referrers[name] = request.Headers.Referer.ToString();
            return Results.Bytes(file, "audio/wav");
        });
        await other.StartAsync(token);
        string files = other.Urls.Single();

        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () => Results.Content($$"""
            <!doctype html><title>Files</title><body>
            <a id="named" href="/file/1" download="named.wav">Named</a>
            <a id="attachment" href="/attachment">Attachment</a>
            <button id="generated">Generate</button>
            <img id="picture" src="/picture.png">
            <a id="open" href="{{files}}/open.wav">Open</a>
            <a id="same" href="{{files}}/same.wav" referrerpolicy="same-origin">Same origin</a>
            <a id="silent" href="{{files}}/silent.wav" rel="noreferrer">Silent</a>
            <button id="nothing">Nothing</button>
            <script>
            document.getElementById('generated').addEventListener('click', () => {
                const link = document.createElement('a');
                link.href = URL.createObjectURL(new Blob(['generated'], { type: 'audio/wav' }));
                link.download = 'generated.wav';
                link.click();
            });
            </script></body>
            """, "text/html"));
        server.MapGet("/file/1", () => Results.Bytes(file, "audio/wav"));
        server.MapGet("/attachment", () => Results.File(file, "application/zip", "attachment.zip"));
        server.MapGet("/picture.png", () => Results.Bytes(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="), "image/png"));
        await server.StartAsync(token);

        string root = Directory.CreateTempSubdirectory("beutl-agent-download").FullName;
        try
        {
            var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
            var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
            project.Items.Add(scene);
            using var vm = new WebBrowserTabViewModel(
                new BrowserEditorContext(scene), new Uri(server.Urls.Single() + "/"), new BrowserProfile(Path.Combine(root, "profile.json")));
            using var view = CreateAgentView(vm);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            window.Content = new ContentControl();
            using var background = new Beutl.Views.BackgroundToolContent(view, () => window);
            var tools = new BrowserTools(new TabDriver(vm));

            foreach ((string id, string name, int length) in new[]
            {
                ("generated", "generated.wav", 9), ("named", "named.wav", file.Length),
                ("attachment", "attachment.zip", file.Length), ("picture", "picture.png", 70),
                ("open", "open.wav", file.Length), ("same", "same.wav", file.Length), ("silent", "silent.wav", file.Length)
            })
            {
                // The tab cancels generated files on Linux before WebKit can download them (#5286).
                if (id == "generated" && OperatingSystem.IsLinux()) continue;
                string element = Value(await tools.BrowserFind(selector: "#" + id, cancellationToken: token)).Matches.Single().Ref;
                BrowserDownloadResponse saved = Value(await tools.BrowserDownload(@ref: element, cancellationToken: token));
                Console.WriteLine($"{id}: {saved.Status} {saved.FileName} {saved.ReceivedBytes}");
                Assert.Multiple(() =>
                {
                    Assert.That(saved.FilePath, Is.EqualTo(Path.Combine(root, "resources", "downloads", name)));
                    Assert.That(new FileInfo(saved.FilePath!).Length, Is.EqualTo(length), id);
                    Assert.That(saved.Page.Url, Is.EqualTo(vm.CurrentUri.AbsoluteUri));
                    Assert.That(vm.CurrentUri.AbsolutePath, Is.EqualTo("/"));
                });
            }

            // Another site learns only what the page lets it.
            lock (referrers)
            {
                Assert.That(referrers, Is.EquivalentTo(new Dictionary<string, string>
                {
                    ["open.wav"] = server.Urls.Single() + "/",
                    ["same.wav"] = "",
                    ["silent.wav"] = ""
                }));
            }

            string nothing = Value(await tools.BrowserFind(selector: "#nothing", cancellationToken: token)).Matches.Single().Ref;
            Assert.That((await tools.BrowserDownload(@ref: nothing, waitSeconds: 2, cancellationToken: token)).Error?.Code,
                Is.EqualTo(ErrorCode.BrowserDownloadFailed));
            // A page in place of the file is no file.
            Assert.That((await tools.BrowserDownload(url: vm.CurrentUri.AbsoluteUri, cancellationToken: token)).Error?.Code,
                Is.EqualTo(ErrorCode.BrowserDownloadFailed));
        }
        finally { Directory.Delete(root, true); }

        Console.WriteLine("The browser tools saved the files of a page.");
    }

    private static WebBrowserTabView CreateAgentView(WebBrowserTabViewModel tab) => new(uri =>
    {
        var browser = new NativeWebView { Source = uri };
        browser.EnvironmentRequested += (_, e) =>
        {
            if (e is AppleWKWebViewEnvironmentRequestedEventArgs apple) apple.NonPersistentDataStore = true;
        };
        return browser;
    }, () => (true, null, false))
    { DataContext = tab };

    private static T Value<T>(ToolResult<T> result)
    {
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message + " " + result.Error?.Hint);
        return result.Value!;
    }

    // One tab as the editor's driver hands it out, without the editor around it.
    private sealed class LossyPage(IBrowserPage page) : IBrowserPage
    {
        private bool _lost;

        public BrowserTabInfo Tab => page.Tab;

        public string Host => page.Host;

        public async ValueTask<string?> RunScriptAsync(string script, CancellationToken cancellationToken)
        {
            string? answer = await page.RunScriptAsync(script, cancellationToken);
            if (_lost) return answer;
            _lost = true;
            return null;
        }

        public ValueTask NavigateAsync(BrowserNavigation navigation, Uri? url, CancellationToken cancellationToken)
            => page.NavigateAsync(navigation, url, cancellationToken);

        public ValueTask DelayAsync(TimeSpan duration, CancellationToken cancellationToken) => page.DelayAsync(duration, cancellationToken);

        public ValueTask<BrowserTabInfo> SettleAsync(TimeSpan timeout, CancellationToken cancellationToken)
            => page.SettleAsync(timeout, cancellationToken);

        public ValueTask StartDownloadAsync(BrowserDownloadRequest? request, CancellationToken cancellationToken)
            => page.StartDownloadAsync(request, cancellationToken);

        public ValueTask<BrowserDownload> ReadDownloadAsync(CancellationToken cancellationToken) => page.ReadDownloadAsync(cancellationToken);

        public ValueTask<string?> ReadOfferedDownloadAsync(CancellationToken cancellationToken)
            => page.ReadOfferedDownloadAsync(cancellationToken);

        public ValueTask DisposeAsync() => page.DisposeAsync();
    }

    private sealed class TabDriver(WebBrowserTabViewModel tab, bool losesFirstAnswer = false) : IBrowserDriver
    {
        public ValueTask<IReadOnlyList<BrowserTabInfo>> ListTabsAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult<IReadOnlyList<BrowserTabInfo>>([]);

        public ValueTask<BrowserTabInfo> OpenTabAsync(Uri? url, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask CloseTabAsync(string tabId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async ValueTask<IBrowserPage> AcquirePageAsync(string? tabId, BrowserPageRequest request, CancellationToken cancellationToken)
        {
            IBrowserPage page = await AcquireAsync(request, cancellationToken);
            return losesFirstAnswer ? new LossyPage(page) : page;
        }

        private Task<IBrowserPage> AcquireAsync(BrowserPageRequest request, CancellationToken cancellationToken)
            => EditorBrowserDriver.OnUiThreadAsync<IBrowserPage>(async () => new EditorBrowserPage(
                tab,
                await tab.Agent.AcquireAsync(
                    request.Access == BrowserAccess.Act ? BrowserAgentAccess.Act : BrowserAgentAccess.Read, request.Destination,
                    navigating: !request.WaitForLoad, () => { }, () => null, cancellationToken),
                () => new BrowserTabInfo(tab.Agent.Id, tab.CurrentUri.AbsoluteUri, tab.PageTitle, tab.IsLoading.Value, true)),
                cancellationToken);
    }
}
