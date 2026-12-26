extern alias CefWorker;

using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

public class PageFilesTests
{
    private string _root = null!;
    private string _outside = null!;
    private PageFiles _files = null!;

    [SetUp]
    public void SetUp()
    {
        string parent = Path.Combine(Path.GetTempPath(), "bt-pf-" + Guid.NewGuid().ToString("N")[..8]);
        _root = Path.Combine(parent, "site");
        _outside = Path.Combine(parent, "secret.txt");
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "index.html"), "<html></html>");
        File.WriteAllText(Path.Combine(_root, "sub", "a.js"), "1");
        File.WriteAllText(Path.Combine(_root, "with space.txt"), "x");
        File.WriteAllText(Path.Combine(_root, "plus+sign.txt"), "x");
        File.WriteAllText(_outside, "secret");
        _files = new PageFiles(_root, "index.html");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);

    [Test]
    public void The_origin_root_serves_the_entry_file()
    {
        Assert.That(_files.Resolve(_files.Origin + "/"), Is.EqualTo(Path.Combine(_root, "index.html")));
        Assert.That(_files.EntryUrl, Is.EqualTo(_files.Origin + "/index.html"));
    }

    [Test]
    public void Urls_map_to_the_files_below_the_folder_with_their_escapes_decoded()
    {
        Assert.That(_files.Resolve(_files.Origin + "/sub/a.js?v=2#x"), Is.EqualTo(Path.Combine(_root, "sub", "a.js")));
        Assert.That(
            _files.Resolve(_files.Origin + "/with%20space.txt"),
            Is.EqualTo(Path.Combine(_root, "with space.txt"))
        );
        // A plus sign in a path is a plus sign, not a space.
        Assert.That(_files.Resolve(_files.Origin + "/plus+sign.txt"), Is.EqualTo(Path.Combine(_root, "plus+sign.txt")));
    }

    [TestCase("/../secret.txt")]
    [TestCase("/%2e%2e/secret.txt")]
    [TestCase("/%2e%2e%2fsecret.txt")]
    [TestCase("/sub/..%2f..%2fsecret.txt")]
    [TestCase("/..%5csecret.txt")]
    [TestCase("/%5C%5Cserver%5Cshare%5Cx.txt")]
    [TestCase("/%5C%5C%3F%5CC:%5CWindows%5Cwin.ini")]
    [TestCase("/C:%5CWindows%5Cwin.ini")]
    [TestCase("/C%3A/Windows/win.ini")]
    [TestCase("/%5CWindows%5Cwin.ini")]
    [TestCase("/index.html:stream")]
    [TestCase("/CON")]
    public void A_path_that_climbs_out_of_the_folder_names_no_file(string path)
    {
        string? resolved = _files.Resolve(_files.Origin + path);
        Assert.That(
            resolved is null || !string.Equals(resolved, _outside, StringComparison.OrdinalIgnoreCase),
            $"resolved to {resolved}"
        );
        Assert.That(
            resolved is null || resolved.StartsWith(_root, StringComparison.Ordinal),
            $"resolved to {resolved}"
        );
    }

    [TestCase("/%5C%5Cserver%5Cshare%5Cx.txt")]
    [TestCase("/C:%5CWindows%5Cwin.ini")]
    [TestCase("/C%3A/Windows/win.ini")]
    [TestCase("/index.html:stream")]
    public void On_Windows_a_name_that_is_a_root_a_drive_or_a_stream_names_no_file(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("On the other systems a backslash or a colon is a letter of a name.");
        }

        Assert.That(_files.Resolve(_files.Origin + path), Is.Null);
    }

    [Test]
    public void A_path_that_is_not_below_the_folder_is_refused_without_looking_at_the_file_system()
    {
        // A name on another machine would be looked up if it were resolved; this one is refused as it is spelled.
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Assert.That(PathContainment.IsInside(_root, @"\\no-such-host-5772.invalid\share\x.txt"), Is.False);
        Assert.That(PathContainment.IsInside(_root, "//no-such-host-5772.invalid/share/x.txt"), Is.False);
        Assert.That(
            PathContainment.IsInside(_root, Path.Combine(Path.GetDirectoryName(_root)!, "secret.txt")),
            Is.False
        );

        Assert.That(clock.ElapsedMilliseconds, Is.LessThan(1000));
    }

    [Test]
    public void A_name_with_a_nul_names_no_file() =>
        Assert.That(_files.Resolve(_files.Origin + "/index.html%00.png"), Is.Null);

    [TestCase("https://example.com/index.html")]
    [TestCase("file:///etc/hosts")]
    [TestCase("https://html-clip.invalid/index.html")]
    public void Other_hosts_name_no_file(string url) => Assert.That(_files.Resolve(url), Is.Null);

    [Test]
    public void The_host_of_another_page_or_of_this_one_with_a_suffix_names_no_file()
    {
        var other = new PageFiles(_root, "index.html");

        Assert.That(other.Origin, Is.Not.EqualTo(_files.Origin), "two pages share an origin");
        Assert.That(_files.Resolve(other.Origin + "/index.html"), Is.Null);
        Assert.That(
            _files.Resolve("http" + _files.Origin[5..] + "/index.html"),
            Is.Null,
            "the page's host over another scheme"
        );
        Assert.That(_files.Resolve(_files.Origin + ".example.com/index.html"), Is.Null);
        Assert.That(_files.Resolve(_files.Origin + ":8443/index.html"), Is.Null, "the page's host on another port");
        Assert.That(_files.IsPageUrl(other.Origin + "/index.html"), Is.False);
        Assert.That(_files.IsPageUrl(_files.Origin + "/index.html"), Is.True);
    }

    [Test]
    public void Every_origin_is_in_the_invalid_domain_and_of_a_site_of_its_own()
    {
        var a = new PageFiles(_root, "index.html");
        var b = new PageFiles(_root, "index.html");

        // A cookie of one page's host cannot be set for the other's: they differ in the label before the top-level domain.
        Assert.That(a.Host, Does.Match("^hc-[0-9a-f]{32}\\.invalid$"));
        Assert.That(a.Host.Split('.')[^1], Is.EqualTo("invalid"));
        Assert.That(a.Host.Split('.').Length, Is.EqualTo(2), "no sub-domain of a shared name");
        Assert.That(a.Host, Is.Not.EqualTo(b.Host));
    }

    [Test]
    public void A_link_that_leaves_the_folder_is_not_followed()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Creating a link needs a privilege on Windows.");
        }

        File.CreateSymbolicLink(Path.Combine(_root, "link.txt"), _outside);
        Directory.CreateSymbolicLink(Path.Combine(_root, "linked-dir"), Path.GetDirectoryName(_root)!);
        File.CreateSymbolicLink(Path.Combine(_root, "inside.txt"), Path.Combine(_root, "with space.txt"));

        Assert.That(_files.Resolve(_files.Origin + "/link.txt"), Is.Null);
        Assert.That(_files.Resolve(_files.Origin + "/linked-dir/secret.txt"), Is.Null);
        // A link that stays inside the folder is fine.
        Assert.That(_files.Resolve(_files.Origin + "/inside.txt"), Is.EqualTo(Path.Combine(_root, "inside.txt")));
    }

    [Test]
    public void A_folder_whose_name_differs_from_the_pages_only_in_case_is_not_the_pages_folder_where_the_names_are_two()
    {
        // On a volume that tells upper and lower case apart these are two folders; on one that does not they are one.
        string parent = Path.GetDirectoryName(_root)!;
        string upper = Path.Combine(parent, "CaseSite");
        string lower = Path.Combine(parent, "casesite");
        Directory.CreateDirectory(upper);
        Directory.CreateDirectory(lower);
        try
        {
            bool two =
                Directory
                    .GetDirectories(parent, "*", SearchOption.TopDirectoryOnly)
                    .Count(d => string.Equals(Path.GetFileName(d), "casesite", StringComparison.OrdinalIgnoreCase))
                == 2;
            File.WriteAllText(Path.Combine(lower, "secret.txt"), "secret");

            bool inside = PathContainment.IsInside(upper, Path.Combine(parent, "casesite", "secret.txt"));

            Assert.That(
                inside,
                Is.Not.EqualTo(two),
                two
                    ? "a sibling that differs in case was taken for the folder"
                    : "the same folder was taken for another"
            );
        }
        finally
        {
            foreach (
                string directory in Directory
                    .GetDirectories(parent, "*", SearchOption.TopDirectoryOnly)
                    .Where(d => string.Equals(Path.GetFileName(d), "casesite", StringComparison.OrdinalIgnoreCase))
            )
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Test]
    public void A_file_next_to_the_page_in_a_folder_of_a_similar_name_is_outside()
    {
        string sibling = _root + "-other";
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "x.txt"), "x");
        try
        {
            Assert.That(PathContainment.IsInside(_root, Path.Combine(sibling, "x.txt")), Is.False);
        }
        finally
        {
            Directory.Delete(sibling, recursive: true);
        }
    }

    [TestCase("a.html", "text/html")]
    [TestCase("a.mjs", "text/javascript")]
    [TestCase("a.woff2", "font/woff2")]
    [TestCase("a.svg", "image/svg+xml")]
    [TestCase("a.json", "application/json")]
    [TestCase("a.unknown", "application/octet-stream")]
    public void Files_are_served_with_the_media_type_a_browser_needs(string name, string expected) =>
        Assert.That(PageFiles.GetMimeType(name), Is.EqualTo(expected));
}

public class RequestPolicyTests
{
    private readonly PageFiles _files = new(Path.GetTempPath(), "index.html");

    [TestCase("{origin}/index.html")]
    [TestCase("{origin}/a/b.png?x=1")]
    [TestCase("data:image/png;base64,AAAA")]
    [TestCase("blob:{origin}/5c4ad5e8-8c63-4f4b-a3e5-0b5e5f1a7e0e")]
    [TestCase("about:blank")]
    public void A_page_may_request_its_own_files_and_data_it_carries(string url) =>
        Assert.That(
            RequestPolicy.AllowsRequest(url.Replace("{origin}", _files.Origin, StringComparison.Ordinal), _files),
            Is.True
        );

    [TestCase("http://127.0.0.1:8080/x")]
    [TestCase("http://localhost/x")]
    [TestCase("https://example.com/")]
    [TestCase("https://html-clip.invalid/")]
    [TestCase("ws://127.0.0.1:1/")]
    [TestCase("wss://example.com/")]
    [TestCase("ftp://example.com/")]
    [TestCase("file:///etc/passwd")]
    [TestCase("chrome://version")]
    [TestCase("blob:https://example.com/abc")]
    [TestCase("")]
    [TestCase(null)]
    public void Everything_else_is_refused(string? url) =>
        Assert.That(RequestPolicy.AllowsRequest(url, _files), Is.False);

    [Test]
    public void The_origin_of_another_page_is_refused_like_any_other()
    {
        var other = new PageFiles(Path.GetTempPath(), "index.html");

        Assert.That(RequestPolicy.AllowsRequest(other.Origin + "/index.html", _files), Is.False);
        Assert.That(RequestPolicy.AllowsRequest("blob:" + other.Origin + "/5c4ad5e8", _files), Is.False);
        Assert.That(RequestPolicy.AllowsNavigation(other.Origin + "/index.html", _files), Is.False);
    }

    [Test]
    public void Navigation_stays_on_the_pages_origin()
    {
        Assert.That(RequestPolicy.AllowsNavigation(_files.Origin + "/index.html", _files), Is.True);
        Assert.That(RequestPolicy.AllowsNavigation("about:blank", _files), Is.True);
        Assert.That(RequestPolicy.AllowsNavigation("https://example.com/", _files), Is.False);
        Assert.That(RequestPolicy.AllowsNavigation("data:text/html,<p>hi", _files), Is.False);
    }
}
