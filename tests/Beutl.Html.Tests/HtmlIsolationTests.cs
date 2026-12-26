using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace Beutl.Html.Tests;

/// <summary>What a page cannot reach: the network, and the files outside its folder.</summary>
[TestFixture]
[NonParallelizable]
public class HtmlIsolationTests
{
    private HtmlWorkerProcess _process = null!;
    private HtmlWorkerClient _client = null!;
    private string _work = null!;

    [OneTimeSetUp]
    public void StartWorker()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _client = new HtmlWorkerClient(_process);
        _work = Path.Combine(Path.GetTempPath(), "bt-iso-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_work);
    }

    [OneTimeTearDown]
    public void StopWorker()
    {
        _process?.Dispose();
        if (_work is not null && Directory.Exists(_work))
        {
            Directory.Delete(_work, recursive: true);
        }
    }

    private Task<HtmlPage> Open(string folder) =>
        _client.OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = folder,
                Width = 320,
                Height = 180,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = TimeSpan.FromSeconds(20),
            }
        );

    // Every way a page can reach out, each settling to "reached" or "blocked"; the box is green when nothing got through.
    private static string NetworkPage(string target) => NetworkPageFor("'" + target + "'");

    // The target is a JavaScript expression: a quoted address, or location.origin for the page's own.
    private static string NetworkPageFor(string targetExpression) =>
        """
            <!doctype html><html><head><meta charset="utf-8"><style>html,body{margin:0;background:transparent}#box{width:100px;height:100px;background:rgb(255,255,0)}</style></head>
            <body><div id="box"></div><script>
            var target = __TARGET__;
            var attempts = [];
            function attempt(run) { attempts.push(new Promise(function (resolve) { try { run(function (reached) { resolve(reached); }); } catch (e) { resolve(false); } setTimeout(function () { resolve(false); }, 2500); })); }
            attempt(function (done) { fetch(target + '/fetch').then(function () { done(true); }, function () { done(false); }); });
            attempt(function (done) { fetch(target + '/fetch-cors', { mode: 'no-cors' }).then(function () { done(true); }, function () { done(false); }); });
            attempt(function (done) { var x = new XMLHttpRequest(); x.open('GET', target + '/xhr'); x.onload = function () { done(true); }; x.onerror = function () { done(false); }; x.send(); });
            attempt(function (done) { var i = new Image(); i.onload = function () { done(true); }; i.onerror = function () { done(false); }; i.src = target + '/img.png'; });
            attempt(function (done) { var s = document.createElement('script'); s.onload = function () { done(true); }; s.onerror = function () { done(false); }; s.src = target + '/script.js'; document.head.appendChild(s); });
            attempt(function (done) { var l = document.createElement('link'); l.rel = 'stylesheet'; l.onload = function () { done(true); }; l.onerror = function () { done(false); }; l.href = target + '/style.css'; document.head.appendChild(l); });
            // A frame fires load whether it arrived or an error page did, so it only tries; the server's count tells the rest.
            attempt(function (done) { var f = document.createElement('iframe'); f.onload = function () { done(false); }; f.onerror = function () { done(false); }; f.src = target + '/frame.html'; document.body.appendChild(f); });
            attempt(function (done) { var w = new WebSocket(target.replace('http', 'ws') + '/ws'); w.onopen = function () { done(true); }; w.onerror = function () { done(false); }; w.onclose = function () { done(false); }; });
            attempt(function (done) { var e = new EventSource(target + '/events'); e.onopen = function () { done(true); }; e.onerror = function () { done(false); }; });
            attempt(function (done) { done(navigator.sendBeacon(target + '/beacon', 'x') && false); });
            document.documentElement.style.setProperty('--x', '1');
            window.__hf = {
              duration: 1,
              seek: function (t) {
                return Promise.all(attempts).then(function (results) {
                  var reached = results.some(function (r) { return r; });
                  document.getElementById('box').style.background = reached ? 'rgb(255,0,0)' : 'rgb(0,255,0)';
                  window.__results = results;
                });
              }
            };
            </script></body></html>
            """.Replace("__TARGET__", targetExpression, StringComparison.Ordinal);

    private async Task<(bool Reached, int Requests)> RunNetworkPage(Func<int, string> target)
    {
        int port = GetFreePort();
        int requests = 0;
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                Interlocked.Increment(ref requests);
                context.Response.StatusCode = 200;
                context.Response.AddHeader("Access-Control-Allow-Origin", "*");
                context.Response.Close();
            }
        });

        string folder = Path.Combine(_work, "net-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"), NetworkPage(target(port)));
        await using HtmlPage page = await Open(folder);
        using HtmlPageFrame frame = await page.RenderAsync(0);
        await Task.Delay(300);
        (byte b, byte g, byte r, byte a) = FrameAssert.Pixel(frame, 50, 50);
        Assert.That(a, Is.EqualTo(255), "the box is drawn");
        return (r == 255 && g == 0, Volatile.Read(ref requests));
    }

    [Test]
    public async Task A_page_cannot_reach_a_server_on_the_machine_and_the_server_sees_nothing()
    {
        (bool reached, int requests) = await RunNetworkPage(port => $"http://127.0.0.1:{port}");

        Assert.That(requests, Is.EqualTo(0), "the listener received a request");
        Assert.That(reached, Is.False, "the page got an answer");
    }

    [Test]
    public async Task The_same_page_does_reach_what_belongs_to_it_which_is_how_the_test_can_tell()
    {
        // The positive control of the test above: the page is able to tell that it got through, as it does for its own
        // origin, so a green box means that nothing reached the server and not that the page could not look.
        string folder = Path.Combine(_work, "own");
        Directory.CreateDirectory(folder);
        foreach (
            string name in new[]
            {
                "fetch",
                "fetch-cors",
                "xhr",
                "img.png",
                "script.js",
                "style.css",
                "frame.html",
                "events",
            }
        )
        {
            File.WriteAllText(Path.Combine(folder, name), name == "frame.html" ? "<html></html>" : "x");
        }

        File.WriteAllText(Path.Combine(folder, "index.html"), NetworkPageFor("location.origin"));
        await using HtmlPage page = await Open(folder);
        using HtmlPageFrame frame = await page.RenderAsync(0);

        (byte b, byte g, byte r, byte a) = FrameAssert.Pixel(frame, 50, 50);
        Assert.That((r, g, a), Is.EqualTo(((byte)255, (byte)0, (byte)255)), "the page reaches its own files");
    }

    [Test]
    public async Task Other_hosts_and_local_files_are_just_as_unreachable()
    {
        // The last two have the shape of a page's origin, and are not the origin of any page that is open.
        foreach (
            string target in new[]
            {
                "https://example.com",
                "http://localhost:9",
                "file:///etc",
                "https://html-clip.invalid.example.com",
                "ftp://127.0.0.1:21",
                "https://html-clip.invalid",
                "https://hc-00000000000000000000000000000000.invalid",
            }
        )
        {
            string folder = Path.Combine(_work, "other-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "index.html"), NetworkPage(target));
            await using HtmlPage page = await Open(folder);
            using HtmlPageFrame frame = await page.RenderAsync(0);

            FrameAssert.AssertPixel(frame, 50, 50, 0, 255, 0, 255);
        }
    }

    [Test]
    public async Task Pages_share_no_storage_with_each_other_nor_with_the_next_time_they_are_opened()
    {
        // Each page looks for what an earlier one left, and then leaves its own. Green: it found nothing.
        string folder = Path.Combine(_work, "storage");
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "index.html"),
            """
            <!doctype html><html><head><meta charset="utf-8"><style>html,body{margin:0;background:transparent}#box{width:100px;height:100px;background:rgb(255,0,0)}</style></head>
            <body><div id="box"></div><script>
            var done = (async function () {
              var found = [];
              if (localStorage.getItem('k') !== null) found.push('localStorage');
              if (document.cookie.indexOf('c=1') >= 0) found.push('cookie');
              try { var dbs = await indexedDB.databases(); if (dbs.some(function (d) { return d.name === 'db'; })) found.push('indexedDB'); } catch (e) { }
              localStorage.setItem('k', 'v');
              document.cookie = 'c=1; path=/';
              await new Promise(function (resolve) { var r = indexedDB.open('db'); r.onsuccess = resolve; r.onerror = resolve; });
              document.getElementById('box').style.background = found.length === 0 ? 'rgb(0,255,0)' : 'rgb(255,0,0)';
            })();
            window.__hf = { duration: 1, seek: function (t) { return done; } };
            </script></body></html>
            """
        );

        await using HtmlPage first = await Open(folder);
        using HtmlPageFrame firstFrame = await first.RenderAsync(0);
        FrameAssert.AssertPixel(firstFrame, 50, 50, 0, 255, 0, 255);

        // The first page is still open, and another opens beside it.
        await using HtmlPage second = await Open(folder);
        using HtmlPageFrame secondFrame = await second.RenderAsync(0);
        FrameAssert.AssertPixel(secondFrame, 50, 50, 0, 255, 0, 255);

        await first.DisposeAsync();

        // The same folder, opened again: the page is new, and what the earlier one kept is not there.
        await using HtmlPage third = await Open(folder);
        using HtmlPageFrame thirdFrame = await third.RenderAsync(0);
        FrameAssert.AssertPixel(thirdFrame, 50, 50, 0, 255, 0, 255);
    }

    [Test]
    public async Task A_page_cannot_read_a_file_outside_its_folder_not_even_through_a_link()
    {
        string folder = Path.Combine(_work, "files", "site");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(_work, "files", "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(folder, "inside.txt"), "ok");
        bool links = !OperatingSystem.IsWindows();
        if (links)
        {
            File.CreateSymbolicLink(Path.Combine(folder, "link.txt"), Path.Combine(_work, "files", "secret.txt"));
        }

        File.WriteAllText(
            Path.Combine(folder, "index.html"),
            """
            <!doctype html><html><head><meta charset="utf-8"><style>html,body{margin:0;background:transparent}div{width:60px;height:60px;display:inline-block}</style></head>
            <body><div id="a"></div><div id="b"></div><div id="c"></div><div id="d"></div><script>
            var results = {};
            function status(id, url) { return fetch(url).then(function (r) { return r.status; }, function () { return -1; }); }
            var jobs = [status('a', 'inside.txt'), status('b', '../secret.txt'), status('c', 'link.txt'), status('d', 'file:///etc/hosts')];
            window.__hf = { duration: 1, seek: function (t) { return Promise.all(jobs).then(function (codes) {
              function paint(id, ok) { document.getElementById(id).style.background = ok ? 'rgb(0,255,0)' : 'rgb(255,0,0)'; }
              paint('a', codes[0] === 200);
              paint('b', codes[1] !== 200);
              paint('c', codes[2] !== 200);
              paint('d', codes[3] !== 200);
            }); } };
            </script></body></html>
            """
        );

        await using HtmlPage page = await Open(folder);
        using HtmlPageFrame frame = await page.RenderAsync(0);

        FrameAssert.AssertPixel(frame, 30, 30, 0, 255, 0, 255); // inside.txt was read
        FrameAssert.AssertPixel(frame, 90, 30, 0, 255, 0, 255); // ../secret.txt was not
        FrameAssert.AssertPixel(frame, 150, 30, 0, 255, 0, 255); // a link out of the folder was not followed
        FrameAssert.AssertPixel(frame, 210, 30, 0, 255, 0, 255); // file: URLs were not
    }

    // The ways to open a socket that no request filter and no name lookup stands in front of: peer connections name their
    // servers by address in the page's own script, and a hint to connect early is not a request at all.
    private const string IceServersScript = """
        var servers = [
          { urls: 'turn:127.0.0.1:__PORT__?transport=tcp', username: 'u', credential: 'c' },
          { urls: 'turn:127.0.0.1:__PORT__?transport=udp', username: 'u', credential: 'c' },
          { urls: 'stun:127.0.0.1:__PORT__' }
        ];
        function connectPeer(scope) {
          var Peer = scope.RTCPeerConnection || scope.webkitRTCPeerConnection;
          if (!Peer) return;
          var pc = new Peer({ iceServers: servers, iceTransportPolicy: 'all' });
          pc.createDataChannel('x');
          pc.createOffer().then(function (o) { return pc.setLocalDescription(o); }).catch(function () {});
        }
        """;

    private const string WorkerReport =
        "postMessage([typeof self.RTCPeerConnection, typeof self.webkitRTCPeerConnection].join());";

    private static string SocketChannelScript(string channel) =>
        channel switch
        {
            "webrtc" => IceServersScript + "try { connectPeer(window); } catch (e) {}",

            // A frame has a window of its own, and with it constructors of its own.
            "webrtc-in-frames" => IceServersScript
                + """
                    var empty = document.createElement('iframe');
                    document.body.appendChild(empty);
                    try { connectPeer(empty.contentWindow); } catch (e) {}
                    var inline = document.createElement('iframe');
                    inline.srcdoc = '<script>' + connectPeer.toString() + ';var servers = ' + JSON.stringify(servers) + '; try { connectPeer(window); } catch (e) {}<\/script>';
                    document.body.appendChild(inline);
                    var own = document.createElement('iframe');
                    own.src = 'inner.html';
                    document.body.appendChild(own);
                    """,

            // The box is blue until both workers have run and said that they have no peer connection to open.
            // Frames of another origin than their parent's can be drawn by another process, which a script installed through
            // the page's own debugging session does not reach: a sandboxed one has an origin of its own, and so does data:.
            "webrtc-in-isolated-frames" => IceServersScript
                + """
                    function frameWithScript(attributes, html) {
                      var f = document.createElement('iframe');
                      for (var name in attributes) f.setAttribute(name, attributes[name]);
                      if (html !== null) f.srcdoc = html;
                      document.body.appendChild(f);
                    }
                    var body = '<script>' + connectPeer.toString() + ';var servers = ' + JSON.stringify(servers) + '; try { connectPeer(window); } catch (e) {}<\/script>';
                    frameWithScript({ sandbox: 'allow-scripts' }, body);
                    frameWithScript({ sandbox: 'allow-scripts allow-same-origin' }, body);
                    frameWithScript({ sandbox: 'allow-scripts', src: 'inner.html' }, null);
                    var viaData = document.createElement('iframe');
                    viaData.src = 'data:text/html;base64,' + btoa(body);
                    document.body.appendChild(viaData);
                    var viaBlob = document.createElement('iframe');
                    viaBlob.setAttribute('sandbox', 'allow-scripts');
                    viaBlob.src = URL.createObjectURL(new Blob([body], { type: 'text/html' }));
                    document.body.appendChild(viaBlob);
                    """,

            "webrtc-in-workers" => IceServersScript
                + """
                    document.getElementById('box').style.background = 'rgb(0,0,255)';
                    var code = 'var servers = ' + JSON.stringify(servers) + ';' + connectPeer.toString() + ' try { connectPeer(self); } catch (e) {} ' + WorkerReport;
                    var heard = 0, bare = true;
                    function onReport(e) {
                      heard++;
                      if (e.data !== 'undefined,undefined') bare = false;
                      if (heard === 2) document.getElementById('box').style.background = bare ? 'rgb(0,255,0)' : 'rgb(255,0,0)';
                    }
                    var inline = new Worker(URL.createObjectURL(new Blob([code])));
                    inline.onmessage = onReport;
                    var file = new Worker('worker.js');
                    file.onmessage = onReport;
                    """.Replace("WorkerReport", "'" + WorkerReport + "'", StringComparison.Ordinal),

            "preconnect" => """
                ['preconnect', 'dns-prefetch', 'prefetch', 'prerender', 'modulepreload'].forEach(function (rel) {
                  var l = document.createElement('link');
                  l.rel = rel;
                  l.href = 'http://127.0.0.1:__PORT__/' + rel;
                  document.head.appendChild(l);
                });
                """,

            "webtransport" => """
                try { var t = new WebTransport('https://127.0.0.1:__PORT__/wt'); t.ready.catch(function () {}); t.closed.catch(function () {}); } catch (e) {}
                """,

            // A document made from a data: URL has an origin of its own, and a policy of its own if it gets one at all.
            "websocket-from-a-data-frame" => """
                var inner = '<script>try { new WebSocket("ws://127.0.0.1:__PORT__/ws"); } catch (e) {} '
                  + 'try { var t = new WebTransport("https://127.0.0.1:__PORT__/wt"); t.ready.catch(function () {}); t.closed.catch(function () {}); } catch (e) {}<\/script>';
                var data = document.createElement('iframe');
                data.src = 'data:text/html;base64,' + btoa(inner);
                document.body.appendChild(data);
                """,

            _ => throw new ArgumentOutOfRangeException(nameof(channel)),
        };

    [TestCase("webrtc")]
    [TestCase("webrtc-in-frames")]
    [TestCase("webrtc-in-isolated-frames")]
    [TestCase("webrtc-in-workers")]
    [TestCase("preconnect")]
    [TestCase("webtransport")]
    [TestCase("websocket-from-a-data-frame")]
    public async Task A_page_cannot_open_a_socket_to_the_machine_either(string channel)
    {
        var bound = BindTcpAndUdpOnOnePort();
        System.Net.Sockets.TcpListener tcp = bound.Tcp;
        using System.Net.Sockets.UdpClient udpSocket = bound.Udp;
        int port = bound.Port;
        int connections = 0;
        int datagrams = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using System.Net.Sockets.TcpClient client = await tcp.AcceptTcpClientAsync();
                    Interlocked.Increment(ref connections);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or System.Net.Sockets.SocketException)
                {
                    return;
                }
            }
        });
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await udpSocket.ReceiveAsync();
                    Interlocked.Increment(ref datagrams);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or System.Net.Sockets.SocketException)
                {
                    return;
                }
            }
        });

        string portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string folder = Path.Combine(_work, "sockets-" + channel);
        Directory.CreateDirectory(folder);
        string attemptScript = SocketChannelScript(channel).Replace("__PORT__", portText, StringComparison.Ordinal);
        const string peer = "try { connectPeer(self); } catch (e) {}";
        File.WriteAllText(
            Path.Combine(folder, "inner.html"),
            "<!doctype html><html><body><script>"
                + IceServersScript.Replace("__PORT__", portText, StringComparison.Ordinal)
                + peer
                + "</script></body></html>"
        );
        File.WriteAllText(
            Path.Combine(folder, "worker.js"),
            IceServersScript.Replace("__PORT__", portText, StringComparison.Ordinal) + peer + WorkerReport
        );
        File.WriteAllText(
            Path.Combine(folder, "index.html"),
            """
            <!doctype html><html><head><meta charset="utf-8"><style>html,body{margin:0;background:transparent}#box{width:100px;height:100px;background:rgb(0,255,0)}</style></head>
            <body><div id="box"></div><script>
            var finished = new Promise(function (resolve) { setTimeout(resolve, 2500); });
            __ATTEMPT__
            window.__hf = { duration: 1, seek: function (t) { return finished; } };
            </script></body></html>
            """.Replace("__ATTEMPT__", attemptScript, StringComparison.Ordinal)
        );

        await using HtmlPage page = await Open(folder);
        using HtmlPageFrame frame = await page.RenderAsync(0);
        await Task.Delay(500);
        tcp.Stop();

        FrameAssert.AssertPixel(frame, 50, 50, 0, 255, 0, 255);
        Assert.That(Volatile.Read(ref connections), Is.EqualTo(0), "something connected to the listener");
        Assert.That(Volatile.Read(ref datagrams), Is.EqualTo(0), "the listener received datagrams");
    }

    [Test]
    public async Task On_macOS_the_processes_that_run_the_page_are_in_the_operating_systems_sandbox()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore("This checks the macOS sandbox.");
        }

        await using HtmlPage page = await Open(CefTestEnvironment.PageFolder("seek-box"));
        int workerPid = _process.ProcessId;
        string ps = Run("/bin/ps", "-ww", "-A", "-o", "pid=,ppid=,command=");
        int[] renderers =
        [
            .. ps.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimStart().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts =>
                    parts.Length == 3 && int.Parse(parts[1]) == workerPid && parts[2].Contains("--type=renderer")
                )
                .Select(parts => int.Parse(parts[0])),
        ];

        Assert.That(renderers, Is.Not.Empty, "a renderer process of the page");
        foreach (int pid in renderers)
        {
            // sandbox_check answers 0 when the process may do what is asked.
            Assert.That(
                SandboxCheck(pid, "file-read-data", "/etc/hosts"),
                Is.Not.EqualTo(0),
                "the renderer must not read /etc/hosts"
            );
            Assert.That(
                SandboxCheck(pid, "file-write-create", Path.Combine(Path.GetTempPath(), "bt-sandbox-probe")),
                Is.Not.EqualTo(0),
                "the renderer must not create files"
            );
            Assert.That(
                SandboxCheck(pid, "network-outbound", null),
                Is.Not.EqualTo(0),
                "the renderer must not open connections"
            );
        }

        // The worker itself is not sandboxed, which shows that the check can tell the two apart.
        Assert.That(SandboxCheck(Environment.ProcessId, "file-read-data", "/etc/hosts"), Is.EqualTo(0));
    }

    private static string Run(string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    private static int SandboxCheck(int pid, string operation, string? path)
    {
        const int FilterNone = 0;
        const int FilterPath = 1;
        return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? SandboxCheckArm64(pid, operation, path is null ? FilterNone : FilterPath, 0, 0, 0, 0, 0, path)
            : SandboxCheckX64(pid, operation, path is null ? FilterNone : FilterPath, path);
    }

    // sandbox_check takes its filter arguments as variadic ones, which Apple's arm64 ABI passes on the stack after the
    // eight registers, so the call pads the registers.
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "sandbox_check")]
    private static extern int SandboxCheckArm64(
        int pid,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string operation,
        int type,
        nint r3,
        nint r4,
        nint r5,
        nint r6,
        nint r7,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? path
    );

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "sandbox_check")]
    private static extern int SandboxCheckX64(
        int pid,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string operation,
        int type,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? path
    );

    // A port that is free for TCP is not always free for UDP: Windows keeps ranges of either apart for itself. The listeners
    // that did not fit stay open until one does, so that the system gives a different port every time.
    private static (
        System.Net.Sockets.TcpListener Tcp,
        System.Net.Sockets.UdpClient Udp,
        int Port
    ) BindTcpAndUdpOnOnePort()
    {
        var rejected = new List<System.Net.Sockets.TcpListener>();
        try
        {
            for (int attempt = 0; attempt < 200; attempt++)
            {
                var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
                tcp.Start();
                int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
                try
                {
                    return (tcp, new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, port)), port);
                }
                catch (System.Net.Sockets.SocketException)
                {
                    rejected.Add(tcp);
                }
            }

            throw new InvalidOperationException("No port is free for both TCP and UDP on this machine.");
        }
        finally
        {
            foreach (System.Net.Sockets.TcpListener tcp in rejected)
            {
                tcp.Stop();
            }
        }
    }

    private static int GetFreePort()
    {
        var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        try
        {
            return ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        finally
        {
            socket.Stop();
        }
    }
}
