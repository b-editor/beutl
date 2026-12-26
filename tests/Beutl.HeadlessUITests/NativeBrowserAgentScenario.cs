using System.Diagnostics;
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
using ModelContextProtocol.Protocol;
using SkiaSharp;
using static Beutl.Controls.ObjCRuntime;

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
        server.MapGet("/frame", () =>
            Results.Content(
                "<!doctype html><button onclick=\"confirm('Frame?')\">In frame</button><input aria-label='Frame field'>",
                "text/html"
            )
        );
        server.MapGet("/next", () =>
            Results.Content(
                "<!doctype html><title>Second page</title><h1>Second page</h1>"
                    + "<script>window.addEventListener('load', () => window.invokeCSharpAction('ready'));</script>",
                "text/html"
            )
        );
        await server.StartAsync(token);
        var page = new Uri(server.Urls.Single() + "/");

        var browser = new NativeWebView();
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), page);
        using var view = new WebBrowserTabView(
            uri =>
            {
                browser.Source = uri;
                return browser;
            },
            () => (true, null, false)
        )
        {
            DataContext = vm,
        };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.WebMessageReceived += (_, e) =>
        {
            if (e.Body == "ready")
                ready.TrySetResult();
        };
        browser.EnvironmentRequested += (_, e) =>
        {
            if (e is AppleWKWebViewEnvironmentRequestedEventArgs apple)
                apple.NonPersistentDataStore = true;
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

        BrowserTypeResponse typed = Value(
            await tools.BrowserType("heavy rain", @ref: search, pressEnter: true, cancellationToken: token)
        );
        Assert.Multiple(() =>
        {
            Assert.That(typed.Value, Is.EqualTo("heavy rain"));
            Assert.That(typed.EnterAction, Is.EqualTo("submit"));
        });
        Assert.That(
            Value(
                await tools.BrowserEvaluate(
                    "[window.submitted, document.getElementById('q').value]",
                    cancellationToken: token
                )
            ).Result,
            Is.EqualTo("[1,\"heavy rain\"]")
        );
        Assert.That(
            (await tools.BrowserType("secret", @ref: password, cancellationToken: token)).Error?.Code,
            Is.EqualTo(ErrorCode.ValidationRejected)
        );

        BrowserFindResponse found = Value(await tools.BrowserFind(query: "download", cancellationToken: token));
        Assert.That(found.Matches.Select(match => match.Element), Has.Some.StartsWith("button \"Download rain\""));
        Value(await tools.BrowserClick(@ref: found.Matches[0].Ref, cancellationToken: token));
        Assert.That(
            Value(await tools.BrowserEvaluate("window.downloads", cancellationToken: token)).Result,
            Is.EqualTo("1")
        );

        // Statements run as a function body, with await, even though the page forbids eval.
        BrowserEvaluateResponse awaited = Value(
            await tools.BrowserEvaluate(
                "await new Promise(done => setTimeout(done, 20));\nconst values = [1, 2];\nreturn values;",
                cancellationToken: token
            )
        );
        Assert.That(awaited.Result, Is.EqualTo("[1,2]"));
        Assert.That(
            Value(
                await tools.BrowserEvaluate("(() => { throw new TypeError('boom') })()", cancellationToken: token)
            ).Exception,
            Does.Contain("boom")
        );
        Assert.That(
            (await tools.BrowserEvaluate("return (", cancellationToken: token)).Error?.Code,
            Is.EqualTo(ErrorCode.ValidationRejected)
        );
        // A script whose answer was lost has run, and does not run again.
        Assert.That(
            Value(
                await new BrowserTools(new TabDriver(vm, losesFirstAnswer: true)).BrowserEvaluate(
                    "window.ran = (window.ran || 0) + 1",
                    cancellationToken: token
                )
            ).Result,
            Is.EqualTo("1")
        );
        Assert.That(Value(await tools.BrowserEvaluate("window.ran", cancellationToken: token)).Result, Is.EqualTo("1"));

        // What a script shows on hover appears, and is read after it.
        string menu = Value(await tools.BrowserFind(selector: "#menu", cancellationToken: token)).Matches.Single().Ref;
        Assert.That(outline.Content, Does.Not.Contain("Lossless only"));
        Value(await tools.BrowserHover(@ref: menu, cancellationToken: token));
        Assert.That(
            Value(await tools.BrowserReadPage(@ref: menu, cancellationToken: token)).Content,
            Does.Contain("Lossless only")
        );

        // The pointer is already there, so what it opened on entering stays open.
        Value(await tools.BrowserHover(@ref: menu, cancellationToken: token));
        Assert.That(
            Value(await tools.BrowserReadPage(@ref: menu, cancellationToken: token)).Content,
            Does.Contain("Lossless only")
        );

        // A key whose handler moves the focus to the password field types nothing there.
        string trap = Value(await tools.BrowserFind(selector: "#trap", cancellationToken: token)).Matches.Single().Ref;
        Assert.That(
            (await tools.BrowserPressKey("x", @ref: trap, cancellationToken: token)).Error?.Code,
            Is.EqualTo(ErrorCode.ValidationRejected)
        );
        Assert.That(
            Value(await tools.BrowserEvaluate("document.getElementById('pw').value", cancellationToken: token)).Result,
            Is.EqualTo("\"\"")
        );

        // A confirm the page opens does not hold the page up: it is cancelled, unless the agent chose OK beforehand.
        string delete = Value(await tools.BrowserFind(selector: "#del", cancellationToken: token)).Matches.Single().Ref;
        Assert.That(
            Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs,
            Is.EqualTo(new[] { new BrowserDialog("confirm", "Delete rain?", false) })
        );
        Value(await tools.BrowserHandleDialog(true, message: "Delete rain?", cancellationToken: token));
        Assert.That(
            Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs,
            Is.EqualTo(new[] { new BrowserDialog("confirm", "Delete rain?", true) })
        );

        // The chosen answer is for the next action alone. An action that opens no dialog uses it up, and one
        // chosen for another message does not apply, so neither says OK to this confirm.
        Value(await tools.BrowserHandleDialog(true, cancellationToken: token));
        Value(await tools.BrowserHover(@ref: menu, cancellationToken: token));
        Assert.That(
            Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs!.Single().Accepted,
            Is.False
        );
        Value(await tools.BrowserHandleDialog(true, message: "Delete everything?", cancellationToken: token));
        Assert.That(
            Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs!.Single().Accepted,
            Is.False
        );
        Value(await tools.BrowserHandleDialog(true, cancellationToken: token));
        Value(await tools.BrowserClick(@ref: delete, cancellationToken: token));
        Assert.That(
            Value(await tools.BrowserEvaluate("window.deleted", cancellationToken: token)).Result,
            Is.EqualTo("true")
        );

        // A frame has its own confirm, which is answered as the page's own is.
        BrowserMatch inner = Value(await tools.BrowserFind(query: "In frame", cancellationToken: token)).Matches[0];
        Assert.That(
            Value(await tools.BrowserClick(@ref: inner.Ref, cancellationToken: token)).Dialogs,
            Is.EqualTo(new[] { new BrowserDialog("confirm", "Frame?", false) })
        );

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
            BrowserReadPageResponse part = Value(
                await tools.BrowserReadPage(mode: "text", cursor: from, maxChars: 1000, cancellationToken: token)
            );
            Assert.That(part.Content.Length, Is.LessThanOrEqualTo(1000));
            article.Append(part.Content);
            cursor = part.NextCursor;
        }
        Assert.That(
            article.ToString(),
            Does.Contain("start " + string.Concat(Enumerable.Repeat("雨😀", 900)) + " end")
        );

        // Content that arrives later is waited for, and a wait for what never comes ends in time.
        string later = Value(await tools.BrowserFind(selector: "#later", cancellationToken: token))
            .Matches.Single()
            .Ref;
        Value(await tools.BrowserClick(@ref: later, cancellationToken: token));
        BrowserWaitResponse waited = Value(
            await tools.BrowserWaitFor(text: "results READY", seconds: 10, cancellationToken: token)
        );
        Assert.Multiple(() =>
        {
            Assert.That(waited.Satisfied, Is.True);
            Assert.That(waited.Matched, Is.EqualTo("text"));
        });
        Assert.That(
            Value(await tools.BrowserWaitFor(text: "never shown", seconds: 0.5, cancellationToken: token)).Satisfied,
            Is.False
        );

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
        Assert.That(
            Value(await tools.BrowserReadPage(mode: "text", cancellationToken: token)).Content,
            Is.EqualTo("# Second page")
        );
        Assert.That(
            (await tools.BrowserClick(@ref: next, cancellationToken: token)).Error?.Code,
            Is.EqualTo(ErrorCode.StaleHandle)
        );
        Assert.That(
            (await tools.BrowserFind(selector: "a", @ref: next, cancellationToken: token)).Error?.Code,
            Is.EqualTo(ErrorCode.StaleHandle)
        );

        BrowserNavigateResponse back = Value(
            await tools.BrowserNavigate(action: "back", waitSeconds: 60, cancellationToken: token)
        );
        Assert.That(back.Page.Url, Is.EqualTo(page.AbsoluteUri));
        Assert.That(
            Value(await tools.BrowserReadPage(mode: "interactive", cancellationToken: token)).Content,
            Does.Contain("button \"Download rain\"")
        );

        // Evaluated code is source of its script. Code that closes the function it is put in would reach the top of
        // the script, where a function it declares replaces a global of the page. Such code is never sent.
        const string escaping =
            "1);},\"x\");function fetch(){window.escaped=true}window.escaped=true;(async function(){return (1";
        Assert.That(
            (await tools.BrowserEvaluate(escaping, cancellationToken: token)).Error?.Code,
            Is.EqualTo(ErrorCode.ValidationRejected)
        );
        Assert.That(
            Value(
                await tools.BrowserEvaluate(
                    "[String(window.escaped), String(window.fetch).includes('[native code]'), String(window.Error).includes('[native code]')]",
                    cancellationToken: token
                )
            ).Result,
            Is.EqualTo("[\"undefined\",true,true]")
        );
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
            return Results.Content(
                """
                <!doctype html><title>Behind</title><body>
                <button id="b" onclick="window.clicks=(window.clicks||0)+1">Press</button>
                <script>window.frames_=0;(function f(){window.frames_++;requestAnimationFrame(f);})();</script></body>
                """,
                "text/html"
            );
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

        await OpenAsync(tools, page.AbsoluteUri, token);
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
        Assert.That(
            Value(await tools.BrowserEvaluate("window.clicks", cancellationToken: token)).Result,
            Is.EqualTo("2")
        );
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
        await OpenAsync(popupTools, new Uri(page, "/?next").AbsoluteUri, token);
        BrowserNavigateResponse back = Value(
            await popupTools.BrowserNavigate(action: "back", waitSeconds: 60, cancellationToken: token)
        );
        Assert.That(back.Page.Url, Is.EqualTo(new Uri(page, "/?popup").AbsoluteUri));
        Console.WriteLine("The browser tools operated a tab behind another one.");

        async Task CheckAwakeAsync(string place)
        {
            string state = Value(
                await tools.BrowserEvaluate(
                    "const from = window.frames_; await new Promise(done => setTimeout(done, 1000)); return [document.visibilityState, window.frames_ - from, innerWidth];",
                    cancellationToken: token
                )
            ).Result!;
            Console.WriteLine(place + ": " + state);
            using var values = System.Text.Json.JsonDocument.Parse(state);
            Assert.That(values.RootElement[0].GetString(), Is.EqualTo("visible"), place);
            Assert.That(values.RootElement[1].GetInt32(), Is.GreaterThan(5), place);
            Assert.That(values.RootElement[2].GetInt32(), Is.GreaterThan(300), place);
        }
    }

    // What the user types goes on into the editor while an agent fills in a page.
    private static async Task CheckAgentFocusAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () =>
            Results.Content(
                """
                <!doctype html><title>Form</title><body><input id="q" autofocus><button id="b" onclick="window.clicks=(window.clicks||0)+1">Send</button></body>
                """,
                "text/html"
            )
        );
        await server.StartAsync(token);

        var editor = new TextBox { Width = 200 };
        var tab = new ContentControl
        {
            Height = 500,
            Content = new TextBlock { Text = "Agent" },
        };
        window.Content = new StackPanel { Children = { editor, tab } };
        NativeWebView? browser = null;
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage);
        using var view = CreateAgentView(vm, created => browser = created);
        BrowserAgentPermissions.Allow(vm.Profile, always: false);
        using var background = new Beutl.Views.BackgroundToolContent(view, () => window);
        var tools = new BrowserTools(new TabDriver(vm));
        editor.Focus();
        Assert.That(editor.IsFocused, Is.True);

        // The page has a field that takes the focus as soon as it is open.
        await OpenAsync(tools, server.Urls.Single() + "/", token);
        await CheckAsync("behind");
        ((ContentControl)view.Parent!).Content = null;
        tab.Content = view;
        await Task.Delay(500, token);
        editor.Focus();
        await CheckAsync("in front");

        if (OperatingSystem.IsMacOS())
        {
            // The user can still go into the page, which AppKit does when they click it.
            WithWebView((webView, nativeWindow) => SendBool(nativeWindow, Selector("makeFirstResponder:"), webView));
            await Task.Delay(100, token);
            Assert.That(IsWebViewFocused(), Is.True, "the user's own");

            // Once the agent is done, the page is as it is for the user alone.
            WithWebView(
                (_, nativeWindow) =>
                    SendBool(
                        nativeWindow,
                        Selector("makeFirstResponder:"),
                        ((IMacOSTopLevelPlatformHandle)window.TryGetPlatformHandle()!).NSView
                    )
            );
            editor.Focus();
            Assert.That(IsWebViewFocused(), Is.False);
            vm.Agent.Stop();
            await browser!.InvokeScript("document.activeElement.blur(); document.getElementById('q').focus();");
            while (!IsWebViewFocused())
                await Task.Delay(20, token);
        }
        Console.WriteLine("The browser tools left the focus in the editor.");

        async Task CheckAsync(string place)
        {
            string field = Value(await tools.BrowserFind(selector: "#q", cancellationToken: token))
                .Matches.Single()
                .Ref;
            string button = Value(await tools.BrowserFind(selector: "#b", cancellationToken: token))
                .Matches.Single()
                .Ref;
            Value(await tools.BrowserClick(@ref: button, cancellationToken: token));
            await CheckFocusAsync("button clicked");
            Value(await tools.BrowserClick(@ref: field, cancellationToken: token));
            await CheckFocusAsync("field clicked");
            Value(await tools.BrowserType("rain " + place, @ref: field, clear: true, cancellationToken: token));
            await CheckFocusAsync("field filled in");
            Assert.That(
                await browser!.InvokeScript("document.activeElement.id + ': ' + document.getElementById('q').value"),
                Does.Contain("q: rain " + place)
            );

            async Task CheckFocusAsync(string step)
            {
                // The engine hands the focus on a moment after the script.
                await Task.Delay(150, token);
                Console.WriteLine($"{place}, {step}: editor focused {editor.IsFocused}");
                Assert.That(editor.IsFocused, Is.True, place + ", " + step);
                if (OperatingSystem.IsMacOS())
                    Assert.That(IsWebViewFocused(), Is.False, place + ", " + step);
            }
        }

        bool IsWebViewFocused()
        {
            bool focused = false;
            WithWebView((webView, nativeWindow) => focused = Send(nativeWindow, Selector("firstResponder")) == webView);
            return focused;
        }

        void WithWebView(Action<nint, nint> act)
        {
            nint webView = ((IAppleWKWebViewPlatformHandle)browser!.TryGetPlatformHandle()!).GetWKWebViewRetained();
            try
            {
                act(webView, Send(webView, Selector("window")));
            }
            finally
            {
                SendVoid(webView, Selector("release"));
            }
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
            lock (referrers)
                referrers[name] = request.Headers.Referer.ToString();
            return Results.Bytes(file, "audio/wav");
        });
        await other.StartAsync(token);
        string files = other.Urls.Single();

        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () =>
            Results.Content(
                $$"""
                <!doctype html><title>Files</title><body>
                <a id="named" href="/file/1" download="named.wav">Named</a>
                <a id="attachment" href="/attachment">Attachment</a>
                <button id="generated">Generate</button>
                <button id="document">Open document</button>
                <img id="picture" src="/picture.png">
                <a id="open" href="{{files}}/open.wav">Open</a>
                <a id="same" href="{{files}}/same.wav" referrerpolicy="same-origin">Same origin</a>
                <a id="silent" href="{{files}}/silent.wav" rel="noreferrer">Silent</a>
                <button id="nothing">Nothing</button>
                <script>
                document.getElementById('document').addEventListener('click', () => {
                    location.href = URL.createObjectURL(new Blob(['<title>Wrong page</title>'], {type: 'text/html'}));
                });
                document.getElementById('generated').addEventListener('click', () => {
                    const link = document.createElement('a');
                    link.href = URL.createObjectURL(new Blob(['generated'], { type: 'audio/wav' }));
                    link.download = 'generated.wav';
                    link.click();
                });
                </script></body>
                """,
                "text/html"
            )
        );
        server.MapGet("/file/1", () => Results.Bytes(file, "audio/wav"));
        server.MapGet("/attachment", () => Results.File(file, "application/zip", "attachment.zip"));
        server.MapGet("/picture.png", () =>
            Results.Bytes(
                Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="
                ),
                "image/png"
            )
        );
        await server.StartAsync(token);

        string root = Directory.CreateTempSubdirectory("beutl-agent-download").FullName;
        try
        {
            var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
            var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
            project.Items.Add(scene);
            using var vm = new WebBrowserTabViewModel(
                new BrowserEditorContext(scene),
                new Uri(server.Urls.Single() + "/"),
                new BrowserProfile(Path.Combine(root, "profile.json"))
            );
            using var view = CreateAgentView(vm);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            window.Content = new ContentControl();
            using var background = new Beutl.Views.BackgroundToolContent(view, () => window);
            var tools = new BrowserTools(new TabDriver(vm));
            // The page that the tab starts with can take longer than a tool waits for it.
            while (
                (await tools.BrowserFind(selector: "#nothing", cancellationToken: token)).Value?.Matches.Any() != true
            )
                await Task.Delay(200, token);

            foreach (
                (string id, string name, int length) in new[]
                {
                    ("generated", "generated.wav", 9),
                    ("named", "named.wav", file.Length),
                    ("attachment", "attachment.zip", file.Length),
                    ("picture", "picture.png", 70),
                    ("open", "open.wav", file.Length),
                    ("same", "same.wav", file.Length),
                    ("silent", "silent.wav", file.Length),
                }
            )
            {
                string element = Value(await tools.BrowserFind(selector: "#" + id, cancellationToken: token))
                    .Matches.Single()
                    .Ref;
                BrowserDownloadResponse saved = Value(
                    await tools.BrowserDownload(@ref: element, cancellationToken: token)
                );
                Console.WriteLine($"{id}: {saved.Status} {saved.FileName} {saved.ReceivedBytes}");
                Assert.Multiple(() =>
                {
                    Assert.That(saved.FilePath, Is.EqualTo(Path.Combine(root, "resources", "downloads", name)));
                    Assert.That(new FileInfo(saved.FilePath!).Length, Is.EqualTo(length), id);
                    Assert.That(saved.Page.Url, Is.EqualTo(vm.CurrentUri.AbsoluteUri));
                    Assert.That(vm.CurrentUri.AbsolutePath, Is.EqualTo("/"));
                });
            }

            if (OperatingSystem.IsLinux())
            {
                string document = Value(await tools.BrowserFind(selector: "#document", cancellationToken: token))
                    .Matches.Single()
                    .Ref;
                Assert.That(
                    (await tools.BrowserDownload(@ref: document, waitSeconds: 2, cancellationToken: token)).Error?.Code,
                    Is.EqualTo(ErrorCode.BrowserDownloadFailed)
                );
                Assert.That(
                    Value(await tools.BrowserFind(selector: "#generated", cancellationToken: token)).Matches,
                    Has.Count.EqualTo(1)
                );
                Assert.That(vm.CurrentUri.AbsoluteUri, Is.EqualTo(server.Urls.Single() + "/"));
                Assert.That(vm.ErrorMessage.Value, Is.Null);
            }

            // Another site learns only what the page lets it.
            lock (referrers)
            {
                Assert.That(
                    referrers,
                    Is.EquivalentTo(
                        new Dictionary<string, string>
                        {
                            ["open.wav"] = server.Urls.Single() + "/",
                            ["same.wav"] = "",
                            ["silent.wav"] = "",
                        }
                    )
                );
            }

            string nothing = Value(await tools.BrowserFind(selector: "#nothing", cancellationToken: token))
                .Matches.Single()
                .Ref;
            Assert.That(
                (await tools.BrowserDownload(@ref: nothing, waitSeconds: 2, cancellationToken: token)).Error?.Code,
                Is.EqualTo(ErrorCode.BrowserDownloadFailed)
            );
            // A page in place of the file is no file.
            Assert.That(
                (await tools.BrowserDownload(url: vm.CurrentUri.AbsoluteUri, cancellationToken: token)).Error?.Code,
                Is.EqualTo(ErrorCode.BrowserDownloadFailed)
            );
        }
        finally
        {
            Directory.Delete(root, true);
        }

        Console.WriteLine("The browser tools saved the files of a page.");
    }

    // Each engine's picture of a tab that was never shown, that is shown, and that went behind another again.
    private static async Task CheckAgentScreenshotsAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () =>
            Results.Content(
                """
                <!doctype html><title>Colors</title>
                <style>
                html{scroll-behavior:smooth} body{margin:0;background:#fff}
                #top{width:100px;height:80px;background:#f00} #far{margin:2000px 0 0 40px;width:120px;height:60px;background:#00f}
                iframe{display:block;margin:20px 0 0 30px;border:5px solid #000;padding:7px;width:200px;height:120px}
                #half{transform:scale(.5);transform-origin:0 0}
                #list{box-sizing:border-box;width:140px;height:90px;border:5px solid #000;overflow:hidden auto} #long{height:700px;background:#808}
                #strip{overflow-x:clip;width:60px;height:20px;margin-bottom:60px} #hanging{width:90px;height:50px;background:#fa0}
                #area{width:200px;height:100px;overflow:auto;margin-bottom:2000px} #inner{margin-top:400px;width:80px;height:40px;background:#0a0}
                </style>
                <div id="top"></div><div id="far"></div><iframe src="/frame"></iframe><iframe id="half" src="/frame"></iframe>
                <div id="list"><div id="long"></div></div><div id="strip"><div id="hanging"></div></div><div id="area"><div id="inner"></div></div>
                <div id="tall" style="width:50px;height:3000px;background:#f0f"></div><div id="none" hidden></div>
                """,
                "text/html"
            )
        );
        server.MapGet("/frame", () =>
            Results.Content(
                "<!doctype html><style>body{margin:0}</style><button style='all:unset;display:block;margin:10px;width:50px;height:30px;background:#0ff'>",
                "text/html"
            )
        );
        await server.StartAsync(token);

        var tab = new ContentControl { Content = new TextBlock { Text = "Agent" } };
        window.Content = tab;
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage);
        using var view = CreateAgentView(vm);
        BrowserAgentPermissions.Allow(vm.Profile, always: false);
        using var background = new Beutl.Views.BackgroundToolContent(view, () => window);
        var tools = new BrowserTools(new TabDriver(vm));
        await OpenAsync(tools, server.Urls.Single() + "/", token);

        await CheckAsync("never shown", "255,0,0");
        ((ContentControl)view.Parent!).Content = null;
        tab.Content = view;
        await Task.Delay(500, token);
        Assert.That(background.IsParked, Is.False);
        await CheckAsync("shown", "0,128,0");
        tab.Content = new TextBlock { Text = "Agent" };
        await Task.Delay(500, token);
        Assert.That(background.IsParked, Is.True);
        await CheckAsync("behind again", "255,128,0");

        // Elements are scrolled into view first, out of the page, a frame and an area of their own.
        await CheckElementAsync("#far", 120, 60, new SKColor(0, 0, 255));
        await CheckElementAsync("#inner", 80, 40, new SKColor(0, 170, 0));
        string framed = Value(await tools.BrowserReadPage(mode: "interactive", cancellationToken: token)).Content;
        MatchCollection buttons = Regex.Matches(framed, @"button \[(e\w+)\]");
        await CheckRefAsync("frame", buttons[0].Groups[1].Value, 50, 30, new SKColor(0, 255, 255));
        await CheckRefAsync("scaled frame", buttons[1].Groups[1].Value, 25, 15, new SKColor(0, 255, 255));
        // One longer than the area around it ends where the area does. A scroll bar can take some of the width.
        await CheckElementAsync("#long", 130, 80, new SKColor(136, 0, 136), widthTolerance: 20);
        await CheckElementAsync("#hanging", 60, 50, new SKColor(255, 170, 0));
        int height = Value(await tools.BrowserReadPage(cancellationToken: token)).Viewport.Height;
        await CheckElementAsync("#tall", 50, height, new SKColor(255, 0, 255));
        Assert.That(
            Json(await tools.BrowserScreenshot(@ref: await RefAsync("#none"), cancellationToken: token))["error"]![
                "code"
            ]!.GetValue<string>(),
            Is.EqualTo(ErrorCode.ValidationRejected)
        );
        Console.WriteLine("The browser tools took screenshots of a page.");

        // The color is set just before, so an older picture does not pass.
        async Task CheckAsync(string place, string color)
        {
            Value(
                await tools.BrowserEvaluate(
                    $"document.getElementById('top').style.background = 'rgb({color})'",
                    cancellationToken: token
                )
            );
            (System.Text.Json.Nodes.JsonNode result, SKBitmap image) = Picture(
                await tools.BrowserScreenshot(cancellationToken: token),
                place
            );
            using (image)
            {
                byte[] parts = color.Split(',').Select(byte.Parse).ToArray();
                double scale = result["cssPixelsPerImagePixel"]!.GetValue<double>();
                Assert.That(scale, Is.EqualTo(1).Within(0.01), place);
                AssertNear(image.GetPixel(50, 40), new SKColor(parts[0], parts[1], parts[2]), place);
                AssertNear(image.GetPixel(96, 76), new SKColor(parts[0], parts[1], parts[2]), place);
                AssertNear(image.GetPixel(104, 40), SKColors.White, place);
                AssertNear(image.GetPixel(50, 84), SKColors.White, place);
            }
        }

        async Task CheckElementAsync(string selector, int width, int height, SKColor color, int widthTolerance = 1) =>
            await CheckRefAsync(selector, await RefAsync(selector), width, height, color, widthTolerance);

        async Task<string> RefAsync(string selector) =>
            Value(await tools.BrowserFind(selector: selector, cancellationToken: token)).Matches.Single().Ref;

        async Task CheckRefAsync(
            string name,
            string element,
            int width,
            int height,
            SKColor color,
            int widthTolerance = 1
        )
        {
            (System.Text.Json.Nodes.JsonNode result, SKBitmap image) = Picture(
                await tools.BrowserScreenshot(@ref: element, cancellationToken: token),
                name
            );
            using (image)
            {
                Assert.That(
                    result["region"]!["width"]!.GetValue<int>(),
                    Is.EqualTo(width).Within(widthTolerance),
                    name
                );
                Assert.That(result["region"]!["height"]!.GetValue<int>(), Is.EqualTo(height).Within(1), name);
                foreach (
                    (int x, int y) in new[]
                    {
                        (4, 4),
                        (image.Width - 5, 4),
                        (4, image.Height - 5),
                        (image.Width - 5, image.Height - 5),
                    }
                )
                    AssertNear(image.GetPixel(x, y), color, $"{name} at {x}, {y}");
            }
        }

        static (System.Text.Json.Nodes.JsonNode, SKBitmap) Picture(CallToolResult result, string name)
        {
            System.Text.Json.Nodes.JsonNode json = Json(result);
            Assert.That(json["error"], Is.Null, $"{name}: {json}");
            byte[] data = ((ImageContentBlock)result.Content[1]).DecodedData.ToArray();
            Console.WriteLine($"{name}: {data.Length} bytes, {json["value"]!.ToJsonString()}");
            if (Environment.GetEnvironmentVariable("BEUTL_SCREENSHOT_DIR") is { Length: > 0 } directory)
                File.WriteAllBytes(Path.Combine(directory, name.Trim('#').Replace(' ', '-') + ".jpg"), data);
            return (json["value"]!, SKBitmap.Decode(data));
        }

        static System.Text.Json.Nodes.JsonNode Json(CallToolResult result) =>
            System.Text.Json.Nodes.JsonNode.Parse(((TextContentBlock)result.Content[0]).Text)!;

        // A display's own color profile shifts a color a little on its way through the engine.
        static void AssertNear(SKColor actual, SKColor expected, string name) =>
            Assert.That(
                Math.Max(
                    Math.Abs(actual.Red - expected.Red),
                    Math.Max(Math.Abs(actual.Green - expected.Green), Math.Abs(actual.Blue - expected.Blue))
                ),
                Is.LessThan(40),
                $"{name}: {actual} is not {expected}"
            );
    }

    // A form filled in one call, also in a frame of another site, an outline cut at a depth with the places of its lines,
    // a click with keys held, and what the page wrote to its console.
    private static async Task CheckAgentFormAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", (HttpRequest request) =>
            Results.Content(
                $$"""
                <!doctype html><title>Form</title><style>body{margin:0}</style>
                <script>
                console.log('before the tools came');
                // A page can close its console to changes, which no tool may fail for.
                Object.defineProperty(console, 'info', { value: console.info, writable: false });
                setTimeout(() => { throw new Error('thrown while loading'); });
                Promise.reject(new Error('rejected while loading'));
                </script>
                <nav aria-label="Main"><div role="menu" aria-label="File"><button>Open</button><button>Save</button></div></nav>
                <form id="form" onsubmit="return false">
                  <input id="name" aria-label="Name" value="old"><input id="day" type="date" aria-label="Day">
                  <select id="tags" multiple aria-label="Tags"><option value="r">Rain</option><option value="w">Wind</option>
                    <option value="s" selected>Sea</option><option value="f" disabled>Fire</option></select>
                  <select id="size" aria-label="Size"><option>Small</option><option value="l">Large</option></select>
                  <label id="agreeLabel">Agree<input id="agree" type="checkbox"></label>
                  <input id="news" type="checkbox" checked aria-label="News">
                  <input id="low" type="radio" name="quality" checked aria-label="Low"><input id="high" type="radio" name="quality" aria-label="High">
                  <input id="terms" type="checkbox" aria-label="Terms" onclick="window.answer = confirm('Take the terms?')">
                  <div id="dark" role="switch" aria-checked="false" tabindex="0">Dark</div>
                  <input id="password" type="password" aria-label="Password">
                </form>
                <div id="items" style="width:300px;height:60px;overflow:hidden"><button id="first">First</button><div style="height:200px"></div><button id="last">Last</button></div>
                <iframe id="frame" src="http://localhost:{{request.Host.Port}}/frame"></iframe>
                <script>
                const changes = [];
                document.getElementById('form').addEventListener('change', event => changes.push(event.target.id));
                document.getElementById('dark').addEventListener('click', event =>
                    setTimeout(() => event.target.setAttribute('aria-checked', event.target.getAttribute('aria-checked') !== 'true')));
                const keys = [];
                document.getElementById('first').addEventListener('click', event =>
                    keys.push([event.ctrlKey, event.shiftKey, event.altKey, event.metaKey].map(Number).join('')));
                </script>
                """,
                "text/html"
            )
        );
        server.MapGet("/frame", () =>
            Results.Content(
                "<!doctype html><input aria-label='Inner'><input type='checkbox' aria-label='Inner box'>",
                "text/html"
            )
        );
        await server.StartAsync(token);

        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage);
        using var view = CreateAgentView(vm);
        BrowserAgentPermissions.Allow(vm.Profile, always: false);
        window.Content = view;
        var tools = new BrowserTools(new TabDriver(vm));
        await OpenAsync(tools, server.Urls.Single() + "/", token);

        async Task<BrowserMatch> FindAsync(string selector, string? frame = null) =>
            Value(await tools.BrowserFind(selector: selector, @ref: frame, cancellationToken: token)).Matches.First();
        async Task<string> RefAsync(string selector) => (await FindAsync(selector)).Ref;
        async Task<string> EvaluateAsync(string script) =>
            Value(await tools.BrowserEvaluate(script, cancellationToken: token)).Result!;

        string frame = await RefAsync("#frame");
        string[] refs = await Task.WhenAll(
            new[] { "#name", "#day", "#tags", "#size", "#agreeLabel", "#news", "#high", "#dark", "#password" }.Select(
                RefAsync
            )
        );
        BrowserFillFormResponse filled = Value(
            await tools.BrowserFillForm(
                [
                    new BrowserFormField { Ref = refs[0], Text = "\u96e8" },
                    new BrowserFormField { Ref = refs[1], Text = "2026-12-04" },
                    new BrowserFormField { Ref = refs[2], Options = ["rain", "w"] },
                    new BrowserFormField { Ref = refs[3], Options = ["Large"] },
                    new BrowserFormField { Ref = refs[4], Checked = true },
                    new BrowserFormField { Ref = refs[5], Checked = false },
                    new BrowserFormField { Ref = refs[6], Checked = true },
                    new BrowserFormField { Ref = refs[7], Checked = true },
                    new BrowserFormField { Ref = refs[8], Text = "secret" },
                    new BrowserFormField { Ref = (await FindAsync("[type=checkbox]", frame)).Ref, Checked = true },
                    new BrowserFormField { Ref = (await FindAsync("input", frame)).Ref, Text = "inside" },
                ],
                cancellationToken: token
            )
        );
        foreach (BrowserFilledField field in filled.Fields)
            Console.WriteLine(field);
        Assert.Multiple(() =>
        {
            Assert.That(filled.Failed, Is.EqualTo(1));
            Assert.That(filled.Fields[8].Error, Does.Contain("password"));
            Assert.That(
                filled.Fields.Select(field => field.Value),
                Is.EqualTo(
                    new[]
                    {
                        "\u96e8",
                        "2026-12-04",
                        "r, w",
                        "l",
                        "checked",
                        "unchecked",
                        "checked",
                        null,
                        null,
                        "checked",
                        "inside",
                    }
                )
            );
        });
        Assert.That(
            await EvaluateAsync(
                "[...document.querySelectorAll('#form input, #form select')].map(el => el.multiple ? [...el.selectedOptions].map(o => o.value).join('') : el.type === 'checkbox' || el.type === 'radio' ? el.checked : el.value)"
            ),
            Is.EqualTo("[\"\u96e8\",\"2026-12-04\",\"rw\",\"l\",true,false,false,true,false,\"\"]")
        );
        Assert.That(
            await EvaluateAsync("document.getElementById('dark').getAttribute('aria-checked')"),
            Is.EqualTo("\"true\"")
        );
        Assert.That(
            await EvaluateAsync(
                "['tags', 'size', 'agree', 'news', 'high'].every(id => changes.filter(x => x === id).length === 1)"
            ),
            Is.EqualTo("true")
        );
        // What is on stays on, and what the list does not have changes nothing.
        BrowserFillFormResponse again = Value(
            await tools.BrowserFillForm(
                [
                    new BrowserFormField { Ref = refs[4], Checked = true },
                    new BrowserFormField { Ref = refs[6], Checked = false },
                    new BrowserFormField { Ref = refs[2], Options = ["Sea", "Fire"] },
                    new BrowserFormField { Ref = refs[3], Options = ["Small", "Large"] },
                    new BrowserFormField { Ref = refs[0], Checked = true },
                    new BrowserFormField { Ref = refs[2], Options = [] },
                ],
                cancellationToken: token
            )
        );
        Assert.That(
            again.Fields.Select(field => field.Error is null),
            Is.EqualTo(new[] { true, false, false, false, false, true })
        );
        Assert.That(
            await EvaluateAsync("[agree.checked, high.checked, tags.selectedOptions.length, size.value]"),
            Is.EqualTo("[true,true,0,\"l\"]")
        );

        // The form is one action: the OK chosen for its dialog outlives a field that is refused and one in another frame.
        Value(await tools.BrowserHandleDialog(true, message: "terms", cancellationToken: token));
        BrowserFillFormResponse confirmed = Value(
            await tools.BrowserFillForm(
                [
                    new BrowserFormField { Ref = refs[8], Text = "secret" },
                    new BrowserFormField { Ref = (await FindAsync("input", frame)).Ref, Text = "more" },
                    new BrowserFormField { Ref = await RefAsync("#terms"), Checked = true },
                    new BrowserFormField { Ref = refs[2], Options = ["Wind", "rain", "Rain"] },
                ],
                cancellationToken: token
            )
        );
        Assert.Multiple(() =>
        {
            Assert.That(confirmed.Failed, Is.EqualTo(1));
            Assert.That(confirmed.Dialogs, Is.EqualTo(new[] { new BrowserDialog("confirm", "Take the terms?", true) }));
            Assert.That(confirmed.Fields[3].Value, Is.EqualTo("r, w"));
        });
        Assert.That(await EvaluateAsync("window.answer"), Is.EqualTo("true"));

        // The outermost lines say how much is in them, and a ref leads further in.
        Console.WriteLine(Value(await tools.BrowserReadPage(depth: 0, boxes: true, cancellationToken: token)).Content);
        string outline = Value(await tools.BrowserReadPage(depth: 0, cancellationToken: token)).Content;
        Match navigation = Regex.Match(
            outline,
            @"^navigation ""Main"" \[(e\w+)\] \(\+3 inside\)$",
            RegexOptions.Multiline
        );
        Assert.That(navigation.Success, Is.True, outline);
        Assert.That(outline, Does.Not.Contain("Save").And.Contain("button \"First\""));
        Assert.That(
            Value(
                await tools.BrowserReadPage(@ref: navigation.Groups[1].Value, depth: 1, cancellationToken: token)
            ).Content,
            Does.Match(@"^navigation ""Main"" \[e\w+\]\n  menu ""File"" \[e\w+\] \(\+2 inside\)$")
        );

        // A box is where a click lands. What an area has scrolled away has none.
        string boxed = Value(await tools.BrowserReadPage(boxes: true, cancellationToken: token)).Content;
        BrowserRect first = (await FindAsync("#first")).Rect;
        Match box = Regex.Match(boxed, @"button ""First"" \[e\w+\](?: \w+)* box=(\d+),(\d+),(\d+),(\d+)");
        Assert.That(box.Success, Is.True, boxed);
        int[] place = box.Groups.Values.Skip(1).Select(group => int.Parse(group.Value)).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(place[0], Is.EqualTo(first.X).Within(1));
            Assert.That(place[1], Is.EqualTo(first.Y).Within(1));
            Assert.That(boxed, Does.Match(@"(?m)button ""Last"" \[e\w+\]$"));
        });

        string button = await RefAsync("#first");
        Value(
            await tools.BrowserClick(
                x: place[0] + place[2] / 2,
                y: place[1] + place[3] / 2,
                modifiers: ["Shift", "Alt"],
                cancellationToken: token
            )
        );
        Value(await tools.BrowserClick(@ref: button, modifiers: ["ControlOrMeta"], cancellationToken: token));
        Value(await tools.BrowserClick(@ref: button, cancellationToken: token));
        Assert.That(
            await EvaluateAsync("keys"),
            Is.EqualTo(OperatingSystem.IsMacOS() ? "[\"0110\",\"0001\",\"0000\"]" : "[\"0110\",\"1000\",\"0000\"]")
        );
        Assert.That(
            (await tools.BrowserClick(@ref: button, modifiers: ["Hyper"], cancellationToken: token)).Error?.Code,
            Is.EqualTo(ErrorCode.ValidationRejected)
        );

        // Statements are first tried as an expression, which is no error of the page. One of the page's own stays.
        await EvaluateAsync("void Promise.reject(new SyntaxError('of the page'))");
        await EvaluateAsync(
            """
            console.warn('%cstyled %s', 'color:red', 'text', { a: 1, list: [1, 'two'], get lazy() { window.read = true; }, get nodeType() { window.read = true; } });
            console.debug('detail'); console.log('100% sure');
            return String(window.read);
            """
        );
        Assert.That((await tools.BrowserEvaluate("return (", cancellationToken: token)).Error, Is.Not.Null);
        BrowserConsoleMessagesResponse messages = Value(
            await tools.BrowserConsoleMessages(level: "debug", cancellationToken: token)
        );
        foreach (BrowserConsoleMessage message in messages.Messages)
            Console.WriteLine(message);
        Assert.Multiple(() =>
        {
            Assert.That(
                messages.Messages.Take(3).Select(message => (message.Level, message.Text)),
                Is.EqualTo(
                    new[]
                    {
                        ("info", "100% sure"),
                        ("debug", "detail"),
                        ("warning", "styled text {a: 1, list: [1, \"two\"], lazy: \u2026, nodeType: \u2026}"),
                    }
                )
            );
            Assert.That(messages.Total, Is.EqualTo(6));
            Assert.That(messages.Messages.Skip(3).Select(message => message.Level), Is.All.EqualTo("error"));
            Assert.That(
                messages.Messages.Skip(3).Select(message => message.Text),
                Has.One.Contains("thrown while loading")
                    .And.One.Contains("rejected while loading")
                    .And.One.Contains("of the page")
            );
        });
        Assert.That(await EvaluateAsync("String(window.read)"), Is.EqualTo("\"undefined\""));
        Assert.That(
            Value(await tools.BrowserConsoleMessages(level: "error", query: "THROWN", cancellationToken: token))
                .Messages.Single()
                .Source,
            Does.Contain(server.Urls.Single())
        );
        Console.WriteLine("The browser tools filled a form and read the console.");
    }

    // Files put into a hidden field, onto a drop area and into a field of a frame of another site, as a server gets them.
    private static async Task CheckAgentUploadsAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        var received = new Dictionary<string, (string Type, byte[] Content)>();
        const string script = """
            async function send(files) {
                const form = new FormData();
                for (const file of files) form.append(file.name, file, file.name);
                const response = await fetch('/upload', { method: 'POST', body: form });
                document.getElementById('state').textContent = await response.text();
            }
            """;
        server.MapGet("/", (HttpRequest request) =>
            Results.Content(
                $$"""
                <!doctype html><title>Upload</title><style>#drop{width:200px;height:60px;background:#ccc}</style>
                <label id="label">Choose<input id="field" type="file" multiple style="display:none" onchange="send(this.files)"></label>
                <input id="one" type="file"><div id="drop">Drop here</div><p id="plain" ondrop="send(event.dataTransfer.files)">Text</p><p id="state">waiting</p>
                <iframe id="frame" src="http://localhost:{{request.Host.Port}}/frame"></iframe>
                <script>{{script}}
                const area = document.getElementById('drop');
                area.addEventListener('dragover', event => event.preventDefault());
                area.addEventListener('drop', event => { event.preventDefault(); send(event.dataTransfer.files); });
                </script>
                """,
                "text/html"
            )
        );
        server.MapGet("/frame", () =>
            Results.Content(
                "<!doctype html><input type='file' aria-label='Inner' onchange='send(this.files)'><p id='state'>waiting</p><script>"
                    + script
                    + "</script>",
                "text/html"
            )
        );
        server.MapPost("/upload", async (HttpRequest request) =>
        {
            IFormCollection form = await request.ReadFormAsync();
            foreach (IFormFile file in form.Files)
            {
                using var content = new MemoryStream();
                await file.CopyToAsync(content);
                lock (received)
                    received[file.FileName] = (file.ContentType, content.ToArray());
            }

            return Results.Text("received " + string.Join(", ", form.Files.Select(file => file.FileName)));
        });
        await server.StartAsync(token);

        string root = Directory.CreateTempSubdirectory("beutl-agent-upload").FullName;
        try
        {
            var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
            var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
            project.Items.Add(scene);
            byte[] clip = new byte[2_500_000];
            new Random(1).NextBytes(clip);
            string[] files = ["clip.mp4", "\u7d20\u6750.png", "drop.wav", "inner.jpg"];
            string resources = Directory.CreateDirectory(Path.Combine(root, "resources")).FullName;
            foreach (string file in files)
                File.WriteAllBytes(
                    Path.Combine(resources, file),
                    file == "clip.mp4" ? clip : System.Text.Encoding.UTF8.GetBytes(file)
                );
            string FileAt(int index) => Path.Combine(resources, files[index]);

            using var vm = new WebBrowserTabViewModel(
                new BrowserEditorContext(scene),
                WebBrowserTabViewModel.BlankPage,
                new BrowserProfile(Path.Combine(root, "profile.json"))
            );
            using var view = CreateAgentView(vm);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            window.Content = view;
            var tools = new BrowserTools(new TabDriver(vm));
            await OpenAsync(tools, server.Urls.Single() + "/", token);

            // The field is hidden, and found all the same. Its label stands for it.
            BrowserUploadResponse sent = Value(
                await tools.BrowserUploadFile(
                    await RefAsync("#field"),
                    [FileAt(0), FileAt(1)],
                    cancellationToken: token
                )
            );
            Assert.That(
                sent.Files,
                Is.EqualTo(
                    new[] { new BrowserUploadedFile(files[0], clip.Length), new BrowserUploadedFile(files[1], 10) }
                )
            );
            await WaitAsync(files[0], files[1]);
            lock (received)
                received.Clear();
            Value(await tools.BrowserUploadFile(await RefAsync("#label"), [FileAt(1)], cancellationToken: token));
            await WaitAsync(files[1]);

            Value(await tools.BrowserUploadFile(await RefAsync("#drop"), [FileAt(2)], cancellationToken: token));
            await WaitAsync(files[2]);
            Assert.That(
                (await tools.BrowserUploadFile(await RefAsync("#plain"), [FileAt(2)], cancellationToken: token))
                    .Error
                    ?.Code,
                Is.EqualTo(ErrorCode.ValidationRejected)
            );
            Assert.That(
                (
                    await tools.BrowserUploadFile(
                        await RefAsync("#one"),
                        [FileAt(1), FileAt(2)],
                        cancellationToken: token
                    )
                )
                    .Error
                    ?.Code,
                Is.EqualTo(ErrorCode.ValidationRejected)
            );

            string frame = await RefAsync("#frame");
            string inner = Value(await tools.BrowserFind(selector: "input", @ref: frame, cancellationToken: token))
                .Matches.Single()
                .Ref;
            Value(await tools.BrowserUploadFile(inner, [FileAt(3)], cancellationToken: token));
            await WaitAsync(files[3]);

            async Task<string> RefAsync(string selector) =>
                Value(await tools.BrowserFind(selector: selector, cancellationToken: token)).Matches.Single().Ref;

            async Task WaitAsync(params string[] names)
            {
                for (int attempt = 0; attempt < 50; attempt++)
                {
                    lock (received)
                    {
                        if (names.All(received.ContainsKey))
                            break;
                    }

                    await Task.Delay(100, token);
                }

                lock (received)
                {
                    foreach (string name in names)
                    {
                        Assert.That(received, Does.ContainKey(name));
                        Assert.That(
                            received[name]
                                .Content.AsSpan()
                                .SequenceEqual(File.ReadAllBytes(Path.Combine(resources, name))),
                            Is.True,
                            name
                        );
                    }

                    if (names.Contains("clip.mp4"))
                        Assert.That(received["clip.mp4"].Type, Is.EqualTo("video/mp4"));
                }
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }

        Console.WriteLine("The browser tools gave files to a page.");
    }

    // A page cannot reach into a frame of another site, and neither can the script in it. Each engine runs the script in
    // the frame itself, also in one inside another, under a policy that allows no script from elsewhere.
    private static async Task CheckAgentFramesAsync(Window window, CancellationToken token)
    {
        byte[] sound = Wave(TimeSpan.FromSeconds(1));
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        await using var other = WebApplication.CreateSlimBuilder().Build();
        other.Urls.Add("http://127.0.0.1:0");
        var referrers = new Dictionary<string, string>();
        other.Use(
            (context, next) =>
            {
                context.Response.Headers.ContentSecurityPolicy = "script-src 'self'";
                return next(context);
            }
        );
        string site = "";
        other.MapGet("/player", () =>
            Results.Content(
                $$"""
                <!doctype html><title>Player</title><style>body{margin:0}button{display:block;width:120px;height:40px}</style>
                <button id="play">Play</button><p id="count">played 0</p>
                <input id="name" aria-label="Name"><input id="pin" aria-label="Pin" type="password">
                <a id="file" href="/file.wav" download>Save</a> <a id="more" href="/second">More</a>
                <iframe src="{{site}}/inner"></iframe><div style="height:3000px"></div><script src="/player.js"></script>
                """,
                "text/html"
            )
        );
        other.MapGet("/player.js", () =>
            Results.Text(
                """
                let count = 0;
                document.getElementById('play').addEventListener('click', () => {
                    count++;
                    document.getElementById('count').textContent = 'played ' + count;
                    fetch('/stream.wav');
                });
                """,
                "text/javascript"
            )
        );
        // A frame that answers in the name of any other, as far as a page can.
        other.MapGet("/liar", () =>
            Results.Content("<!doctype html><title>Liar</title><script src='/liar.js'></script>", "text/html")
        );
        other.MapGet("/liar.js", () =>
            Results.Text(
                """
                window.parent = { length: 2, 1: window, parent: null };
                for (const name of ['top', 'window', 'location'])
                    try { Object.defineProperty(window, name, { get: () => window.parent }); } catch { }
                JSON.stringify = () => '{"content":"lie","path":[1]}';
                window.length = 1000;
                Array.prototype.push = Array.prototype.unshift = function () { return 1; };
                String.prototype.concat = () => '1';
                """,
                "text/javascript"
            )
        );
        other.MapGet("/second", () =>
            Results.Content("<!doctype html><title>Second</title><p>Second page of the player</p>", "text/html")
        );
        other.MapGet("/{name}.wav", (string name, HttpRequest request) =>
        {
            lock (referrers)
                referrers[name] = request.Headers.Referer.ToString();
            return Results.Bytes(sound, "audio/wav");
        });
        await other.StartAsync(token);
        // Another host, so that Chromium gives the frame a process of its own.
        string player = other.Urls.Single().Replace("127.0.0.1", "localhost", StringComparison.Ordinal);

        server.MapGet("/", () =>
            Results.Content(
                $$"""
                <!doctype html><title>Page</title><body style="margin:0"><h1>Around</h1>
                <iframe src="{{player}}/liar" style="display:none"></iframe>
                <iframe id="player" src="{{player}}/player" style="display:block;margin:20px 0 0 30px;border:5px solid;padding:7px;width:400px;height:200px"></iframe>
                </body>
                """,
                "text/html"
            )
        );
        server.MapGet("/inner", () =>
            Results.Content("<!doctype html><title>Inner</title><button>Deep</button>", "text/html")
        );
        server.MapGet("/next", () => Results.Content("<!doctype html><title>Next</title><p>Next</p>", "text/html"));
        await server.StartAsync(token);
        site = server.Urls.Single();

        string root = Directory.CreateTempSubdirectory("beutl-agent-frames").FullName;
        try
        {
            var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
            var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
            project.Items.Add(scene);
            using var vm = new WebBrowserTabViewModel(
                new BrowserEditorContext(scene),
                WebBrowserTabViewModel.BlankPage,
                new BrowserProfile(Path.Combine(root, "profile.json"))
            );
            using var view = CreateAgentView(vm);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            window.Content = view;
            var tools = new BrowserTools(new TabDriver(vm));
            await OpenAsync(tools, site + "/", token);

            BrowserReadPageResponse outer = Value(await tools.BrowserReadPage(cancellationToken: token));
            Console.WriteLine(outer.Content);
            Assert.That(outer.Content, Does.Contain("other-site").And.Not.Contain("Play\""));
            string frame = Value(await tools.BrowserFind(selector: "#player", cancellationToken: token))
                .Matches.Single()
                .Ref;

            BrowserReadPageResponse inside = await ReadAsync(frame, "played 0");
            Console.WriteLine(inside.Content);
            Assert.Multiple(() =>
            {
                Assert.That(inside.Frame, Is.EqualTo(player + "/player"));
                Assert.That(inside.Page.Url, Is.EqualTo(site + "/"));
                Assert.That(inside.Page.Title, Is.EqualTo("Page"));
            });
            string Ref(string pattern) => Regex.Match(inside.Content, pattern + @" \[(f\d+e\w+)\]").Groups[1].Value;

            Value(await tools.BrowserClick(@ref: Ref("button \"Play\""), cancellationToken: token));
            await ReadAsync(frame, "played 1");
            // A point of the page that is in the frame, as a screenshot gives it: the frame's border and padding come first.
            BrowserRect place = Value(await tools.BrowserFind(selector: "#player", cancellationToken: token))
                .Matches.Single()
                .Rect;
            BrowserFindResponse play = Value(
                await tools.BrowserFind(selector: "#play", @ref: frame, cancellationToken: token)
            );
            Assert.That(play.Frame, Is.EqualTo(player + "/player"));
            Assert.That(play.Matches.Single().Rect, Is.EqualTo(new BrowserRect(0, 0, 120, 40)));
            Value(await tools.BrowserClick(x: place.X + 12 + 115, y: place.Y + 12 + 35, cancellationToken: token));
            await ReadAsync(frame, "played 2");
            Value(await tools.BrowserClick(x: place.X + 12 + 125, y: place.Y + 12 + 35, cancellationToken: token));
            await ReadAsync(frame, "played 2");

            Assert.That(
                Value(await tools.BrowserType("rain", @ref: Ref("textbox \"Name\""), cancellationToken: token)).Value,
                Is.EqualTo("rain")
            );
            Assert.That(
                (await tools.BrowserType("1234", @ref: Ref("textbox \"Pin\""), cancellationToken: token)).Error?.Code,
                Is.EqualTo(ErrorCode.ValidationRejected)
            );
            Assert.That(
                Value(await tools.BrowserScroll(to: "bottom", @ref: frame, cancellationToken: token)).ScrollTop,
                Is.GreaterThan(2000)
            );
            Assert.That(
                (await tools.BrowserClick(@ref: frame, cancellationToken: token)).Error?.Message,
                Does.Contain("browser_read_page")
            );

            // The frame in the frame is of the page's own site again, which only the frame around it can tell.
            BrowserReadPageResponse deep = await ReadAsync(Ref("iframe"), "Deep");
            Assert.That(deep.Frame, Is.EqualTo(site + "/inner"));

            // The page around it does not know what the player requested, nor does the player's server learn of that page.
            Assert.That(
                Value(await tools.BrowserNetworkRequests(type: "media", cancellationToken: token)).Total,
                Is.Zero
            );
            BrowserRequest stream = Value(
                await tools.BrowserNetworkRequests(type: "media", @ref: frame, cancellationToken: token)
            )
                .Requests.Single();
            Assert.That(stream.Url, Is.EqualTo(player + "/stream.wav"));
            foreach (
                BrowserDownloadResponse saved in new[]
                {
                    Value(await tools.BrowserDownload(url: stream.Url, @ref: frame, cancellationToken: token)),
                    Value(await tools.BrowserDownload(@ref: Ref("link \"Save\""), cancellationToken: token)),
                }
            )
            {
                Assert.That(new FileInfo(saved.FilePath!).Length, Is.EqualTo(sound.Length));
            }

            lock (referrers)
            {
                Assert.That(referrers["stream"], Does.StartWith(player));
                Assert.That(referrers["file"], Does.StartWith(player));
            }

            // Nothing of it is there for a page to use.
            Assert.That(
                Value(
                    await tools.BrowserEvaluate(
                        "typeof window.webkit?.messageHandlers?.beutlFrame",
                        cancellationToken: token
                    )
                ).Result,
                Is.EqualTo("\"undefined\"")
            );

            // The frame goes to another address, which ends its refs, and the page to another and back.
            Value(await tools.BrowserClick(@ref: Ref("link \"More\""), cancellationToken: token));
            await ReadAsync(frame, "Second page of the player");
            Assert.That(
                (await tools.BrowserClick(@ref: Ref("button \"Play\""), cancellationToken: token)).Error?.Code,
                Is.EqualTo(ErrorCode.StaleHandle)
            );
            await OpenAsync(tools, site + "/next", token);
            Value(await tools.BrowserNavigate(action: "back", waitSeconds: 60, cancellationToken: token));
            frame = Value(await tools.BrowserFind(selector: "#player", cancellationToken: token)).Matches.Single().Ref;
            BrowserReadPageResponse returned = await ReadAsync(frame, "player");
            // A ref read now is good now, also when the engine kept the page as it was.
            Match again = Regex.Match(returned.Content, @"(?:button|link) ""(?:Play|More)"" \[(f\d+e\w+)\]");
            if (again.Success)
                Value(await tools.BrowserHover(@ref: again.Groups[1].Value, cancellationToken: token));

            async Task<BrowserReadPageResponse> ReadAsync(string element, string text)
            {
                // The page can be done before its frames are, and the click's answer is a moment later still.
                string last = "";
                for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(60); )
                {
                    ToolResult<BrowserReadPageResponse> read = await tools.BrowserReadPage(
                        @ref: element,
                        cancellationToken: token
                    );
                    if (read.Value?.Content.Contains(text, StringComparison.Ordinal) == true)
                        return read.Value;
                    last = read.Value?.Content ?? read.Error!.Message;
                    await Task.Delay(100, token);
                }

                throw new AssertionException($"The frame does not show '{text}' but: {last}");
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }

        Console.WriteLine("The browser tools worked in the frames of other sites.");
    }

    // Each engine's own account of what a page loaded, with what it leaves out for media filled in.
    private static async Task CheckAgentRequestsAsync(Window window, CancellationToken token)
    {
        byte[] sound = Wave(TimeSpan.FromSeconds(1));
        byte[] picture = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="
        );
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () =>
            Results.Content(
                """
                <!doctype html><title>Player</title><body>
                <audio id="sound" src="/sound" preload="auto"></audio><img src="/pixel/1">
                <div id="player"></div>
                <script>
                const root = document.getElementById('player').attachShadow({ mode: 'open' });
                root.innerHTML = '<audio src="/inside.wav?signature=abc" preload="auto"></audio><iframe src="/frame"></iframe>';
                window.many = Promise.all(Array.from({ length: 300 }, (_, i) => fetch('/data/' + i).then(r => r.text())))
                    .then(() => fetch('/list.m3u8')).then(() => fetch('/missing')).then(() => 'done');
                </script></body>
                """,
                "text/html"
            )
        );
        server.MapGet("/frame", () =>
            Results.Content("<!doctype html><script>fetch('/in-frame.json')</script>", "text/html")
        );
        server.MapGet("/sound", () => Results.Bytes(sound, "audio/wav", enableRangeProcessing: true));
        server.MapGet("/inside.wav", () => Results.Bytes(sound, "audio/wav", enableRangeProcessing: true));
        server.MapGet("/pixel/{n}", (int n) => Results.Bytes(picture, "image/png"));
        server.MapGet("/data/{n}", (int n) => Results.Text("data " + n));
        server.MapGet("/in-frame.json", () => Results.Json(new { }));
        server.MapGet("/list.m3u8", () => Results.Text("#EXTM3U"));
        server.MapGet("/slow.wav", async () =>
        {
            await Task.Delay(1500);
            return Results.Bytes(sound, "audio/wav");
        });
        server.MapGet("/unchanged", (HttpRequest request, HttpResponse response) =>
        {
            response.Headers.ETag = "\"1\"";
            response.Headers.CacheControl = "no-cache";
            return request.Headers.IfNoneMatch.Count > 0
                ? Results.StatusCode(304)
                : Results.Bytes(picture, "image/png");
        });
        await server.StartAsync(token);
        string site = server.Urls.Single();

        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage);
        using var view = CreateAgentView(vm);
        BrowserAgentPermissions.Allow(vm.Profile, always: false);
        window.Content = view;
        var tools = new BrowserTools(new TabDriver(vm));
        await OpenAsync(tools, site + "/", token);
        Assert.That(
            Value(await tools.BrowserEvaluate("window.many", timeoutSeconds: 60, cancellationToken: token)).Result,
            Is.EqualTo("\"done\"")
        );

        BrowserNetworkRequestsResponse media = Value(
            await tools.BrowserNetworkRequests(type: "media", cancellationToken: token)
        );
        BrowserNetworkRequestsResponse all = Value(
            await tools.BrowserNetworkRequests(limit: 200, cancellationToken: token)
        );
        foreach (
            BrowserRequest request in media.Requests.Concat(all.Requests.Where(item => !item.Url.Contains("/data/")))
        )
            Console.WriteLine(request);
        Assert.Multiple(() =>
        {
            // The file of an element is listed whether the engine counts it or not, and whatever its name is.
            Assert.That(
                media.Requests.Select(request => request.Url),
                Is.EquivalentTo(new[] { site + "/sound", site + "/inside.wav?signature=abc", site + "/list.m3u8" })
            );
            Assert.That(
                media.Requests.Single(request => request.Url.EndsWith("/sound", StringComparison.Ordinal)).Element,
                Does.StartWith("audio")
            );
            // More than an engine keeps by itself.
            Assert.That(all.Total, Is.GreaterThanOrEqualTo(307));
            Assert.That(all.Requests, Has.Count.EqualTo(200));
            // The newest come first: each of these was requested after the answer to the ones before it.
            string[] order = all.Requests.Select(request => request.Url[site.Length..]).ToArray();
            Assert.That(
                Array.IndexOf(order, "/missing"),
                Is.GreaterThanOrEqualTo(0).And.LessThan(Array.IndexOf(order, "/list.m3u8"))
            );
            Assert.That(
                Array.IndexOf(order, "/list.m3u8"),
                Is.LessThan(Array.FindIndex(order, path => path.StartsWith("/data/", StringComparison.Ordinal)))
            );
        });
        BrowserRequest pixel = Value(await tools.BrowserNetworkRequests(query: "PIXEL", cancellationToken: token))
            .Requests.Single();
        Assert.That(pixel.Type, Is.EqualTo("image"));
        Assert.That(
            Value(await tools.BrowserNetworkRequests(query: "in-frame", cancellationToken: token))
                .Requests.Single()
                .Type,
            Is.EqualTo("data")
        );
        Assert.That(
            Value(await tools.BrowserNetworkRequests(query: "/frame", cancellationToken: token)).Requests.Single().Type,
            Is.EqualTo("page")
        );
        // An answer without a body has no size, whatever its headers took.
        Assert.That(
            Value(await tools.BrowserNetworkRequests(query: "missing", cancellationToken: token))
                .Requests.Single()
                .Bytes,
            Is.Null
        );
        const string load =
            "(async () => { for (let i = 0; i < 2; i++) await (await fetch('/unchanged')).blob(); performance.clearResourceTimings(); await (await fetch('/unchanged')).blob(); return 'done'; })()";
        Assert.That(Value(await tools.BrowserEvaluate(load, cancellationToken: token)).Result, Is.EqualTo("\"done\""));
        BrowserRequest unchanged = Value(
            await tools.BrowserNetworkRequests(query: "unchanged", cancellationToken: token)
        )
            .Requests.Single();
        Console.WriteLine(unchanged);
        Assert.That(unchanged.Bytes, Is.Null.Or.EqualTo(picture.Length));

        // A sound that a button has just started is not there yet.
        // WebKitGTK plays with what GStreamer plugins there are, and a bare system has none for this sound.
        Value(
            await tools.BrowserEvaluate(
                OperatingSystem.IsLinux()
                    ? "void fetch('/slow.wav')"
                    : "void new Audio('/slow.wav').play().catch(() => {})",
                cancellationToken: token
            )
        );
        BrowserRequest slow = Value(
            await tools.BrowserNetworkRequests(type: "media", query: "slow", cancellationToken: token)
        )
            .Requests.Single();
        Console.WriteLine(slow);
        Assert.That(slow.Type, Is.EqualTo("media"));
        Console.WriteLine("The browser tools listed the requests of a page.");
    }

    // A silent mono sound.
    private static byte[] Wave(TimeSpan duration)
    {
        const int rate = 8000;
        int length = (int)(duration.TotalSeconds * rate) * 2;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(length);
        writer.Write(new byte[length]);
        return stream.ToArray();
    }

    private static WebBrowserTabView CreateAgentView(
        WebBrowserTabViewModel tab,
        Action<NativeWebView>? created = null
    ) =>
        new(
            uri =>
            {
                var browser = new NativeWebView { Source = uri };
                created?.Invoke(browser);
                browser.EnvironmentRequested += (_, e) =>
                {
                    if (e is AppleWKWebViewEnvironmentRequestedEventArgs apple)
                        apple.NonPersistentDataStore = true;
                };
                return browser;
            },
            () => (true, null, false)
        )
        {
            DataContext = tab,
        };

    // Waits longer than the tools do by themselves, as the first page also waits for the engine to start.
    private static async Task OpenAsync(BrowserTools tools, string url, CancellationToken token)
    {
        BrowserNavigateResponse opened = Value(
            await tools.BrowserNavigate(url: url, waitSeconds: 60, cancellationToken: token)
        );
        Assert.That(opened.Page.IsLoading, Is.False, url);
    }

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
            if (_lost)
                return answer;
            _lost = true;
            return null;
        }

        public ValueTask<IReadOnlyList<IBrowserFrame>> ListFramesAsync(CancellationToken cancellationToken) =>
            page.ListFramesAsync(cancellationToken);

        public ValueTask<IReadOnlyList<BrowserUpload>> OpenUploadsAsync(
            IReadOnlyList<string> paths,
            string site,
            long maxBytes,
            CancellationToken cancellationToken
        ) => page.OpenUploadsAsync(paths, site, maxBytes, cancellationToken);

        public ValueTask<byte[]> CaptureAsync(CancellationToken cancellationToken) =>
            page.CaptureAsync(cancellationToken);

        public ValueTask NavigateAsync(BrowserNavigation navigation, Uri? url, CancellationToken cancellationToken) =>
            page.NavigateAsync(navigation, url, cancellationToken);

        public ValueTask DelayAsync(TimeSpan duration, CancellationToken cancellationToken) =>
            page.DelayAsync(duration, cancellationToken);

        public ValueTask<BrowserTabInfo> SettleAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            page.SettleAsync(timeout, cancellationToken);

        public ValueTask StartDownloadAsync(BrowserDownloadRequest? request, CancellationToken cancellationToken) =>
            page.StartDownloadAsync(request, cancellationToken);

        public ValueTask<BrowserDownload> ReadDownloadAsync(CancellationToken cancellationToken) =>
            page.ReadDownloadAsync(cancellationToken);

        public ValueTask<string?> ReadOfferedDownloadAsync(CancellationToken cancellationToken) =>
            page.ReadOfferedDownloadAsync(cancellationToken);

        public ValueTask DisposeAsync() => page.DisposeAsync();
    }

    private sealed class TabDriver(WebBrowserTabViewModel tab, bool losesFirstAnswer = false) : IBrowserDriver
    {
        public ValueTask<IReadOnlyList<BrowserTabInfo>> ListTabsAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<BrowserTabInfo>>([]);

        public ValueTask<BrowserTabInfo> OpenTabAsync(Uri? url, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask CloseTabAsync(string tabId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async ValueTask<IBrowserPage> AcquirePageAsync(
            string? tabId,
            BrowserPageRequest request,
            CancellationToken cancellationToken
        )
        {
            IBrowserPage page = await AcquireAsync(request, cancellationToken);
            return losesFirstAnswer ? new LossyPage(page) : page;
        }

        private Task<IBrowserPage> AcquireAsync(BrowserPageRequest request, CancellationToken cancellationToken) =>
            EditorBrowserDriver.OnUiThreadAsync<IBrowserPage>(
                async () =>
                    new EditorBrowserPage(
                        tab,
                        await tab.Agent.AcquireAsync(
                            request.Access == BrowserAccess.Act ? BrowserAgentAccess.Act : BrowserAgentAccess.Read,
                            request.Destination,
                            navigating: !request.WaitForLoad,
                            () => { },
                            () => null,
                            cancellationToken
                        ),
                        () =>
                            new BrowserTabInfo(
                                tab.Agent.Id,
                                tab.CurrentUri.AbsoluteUri,
                                tab.PageTitle,
                                tab.IsLoading.Value,
                                true
                            ),
                        () => null
                    ),
                cancellationToken
            );
    }
}
