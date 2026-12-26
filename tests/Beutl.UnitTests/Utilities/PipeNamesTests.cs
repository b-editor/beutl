using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Beutl.Utilities;

namespace Beutl.UnitTests.Utilities;

[TestFixture]
[UnsupportedOSPlatform("windows")]
public class PipeNamesTests
{
    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OpenMode = (UnixFileMode)0x1ED; // 0755
    private const UnixFileMode PermissionBits = (UnixFileMode)0x1FF;
    private const string RuntimePrefix = "CoreFxPipe_";

    // Where Chromium makes the socket of its lock on a profile, inside the temporary folder: the path that stops the HTML worker.
    private const string ProgramSocket = "org.chromium.Chromium.XXXXXX/SingletonSocket";

    // The names the three users of PipeNames make: the HTML worker's, the FFmpeg worker's and the link broker's.
    private static readonly string[] s_names =
    [
        "beutl-cef-" + new string('a', 32),
        "beutl-ff-" + new string('b', 32),
        "beutl-install-" + new string('c', 24),
    ];

    private string _root = null!;
    private string _parent = null!;

    private static uint UserId => PipeNames.GetEffectiveUserId();

    [SetUp]
    public void SetUp()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows pipes are not sockets, and have no path.");
        }

        _root = Path.Combine(Path.GetTempPath(), "bt-pn-" + Guid.NewGuid().ToString("N")[..8]);
        _parent = Path.Combine(_root, "tmp");
        Directory.CreateDirectory(_parent);
    }

    [TearDown]
    public void TearDown()
    {
        if (_root is not null && Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // A temporary folder path of that many characters, with its slashes.
    private static string Folder(int length) => "/" + new string('t', length - 2) + "/";

    // What a domain socket's path can hold: sun_path is 104 bytes on macOS and 108 on Linux, less the terminator.
    private static int SocketPathLimit()
    {
        if (OperatingSystem.IsMacOS())
        {
            return 103;
        }

        if (OperatingSystem.IsLinux())
        {
            return 107;
        }

        Assert.Ignore("The socket path limit is only known for macOS and Linux.");
        return 0;
    }

    [Test]
    public async Task The_connected_worker_uses_its_pipe_after_the_name_is_gone()
    {
        string path = PipeNames.ForWorker("beutl-test-");
        const PipeOptions options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        using var server = new NamedPipeServerStream(path, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, options);
        using var client = new NamedPipeClientStream(".", path, PipeDirection.InOut, options);
        Assert.That(
            File.GetUnixFileMode(path) & PermissionBits,
            Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite)
        );
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync(5000))
            .WaitAsync(TimeSpan.FromSeconds(10));
        PipeNames.UnlinkWorkerSocket(path);
        Assert.That(PipeNames.Inspect(path), Is.Null);
        client.WriteByte(42);
        Assert.That(server.ReadByte(), Is.EqualTo(42));
    }

    [Test]
    public void Only_the_socket_of_a_dead_host_is_reaped()
    {
        const string prefix = "beutl-ff-";
        // Keep the socket path short even if the framework's temporary folder is long.
        string folder = PipeNames.EnsurePrivateFolder("/tmp", "bt-" + Guid.NewGuid().ToString("N")[..8], UserId);
        try
        {
            CheckReaping(folder, prefix);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void A_worker_name_moved_to_the_short_folder_can_be_bound_as_a_socket()
    {
        string folder = "/" + new string('t', 69);
        string? previous = Environment.GetEnvironmentVariable("TMPDIR");
        string? path = null;
        Environment.SetEnvironmentVariable("TMPDIR", folder);
        try
        {
            path = PipeNames.ForWorker("beutl-test-");
            Assert.That(Path.IsPathRooted(path), Is.True);
            Assert.That(Path.GetDirectoryName(path), Is.Not.EqualTo(folder));

            Assert.That(Path.GetFileName(path), Does.StartWith("beutl-test-"));
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(path));
            Assert.That(PipeNames.Inspect(path)?.IsSocket, Is.True);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", previous);
            if (path is not null)
            {
                File.Delete(path);
            }
        }
    }

    [Test]
    public void Reaping_leaves_names_that_are_not_sockets_of_a_dead_host()
    {
        const string prefix = "beutl-ff-";
        string folder = PipeNames.EnsurePrivateFolder("/tmp", "bt-" + Guid.NewGuid().ToString("N")[..8], UserId);
        try
        {
            string noDash = Path.Combine(folder, prefix + "missing");
            string badPid = Path.Combine(folder, prefix + "x-" + Guid.NewGuid().ToString("N"));
            string zeroPid = Path.Combine(folder, prefix + "0-" + Guid.NewGuid().ToString("N"));
            string badGuid = Path.Combine(folder, prefix + int.MaxValue + "-not-a-guid");
            foreach (string path in new[] { noDash, badPid, zeroPid })
            {
                File.WriteAllText(path, "kept");
            }

            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(badGuid));
            PipeNames.ReapWorkerSockets(folder, prefix);
            PipeNames.ReapWorkerSockets(noDash, prefix);

            Assert.That(new[] { noDash, badPid, zeroPid }.All(File.Exists), Is.True);
            Assert.That(PipeNames.Inspect(badGuid)?.IsSocket, Is.True);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void Unlinking_a_path_that_cannot_be_examined_does_not_throw()
    {
        string path = Path.Combine(Path.GetTempPath(), new string('u', 4096));

        Assert.That(() => PipeNames.UnlinkWorkerSocket(path), Throws.Nothing);
        Assert.That(() => PipeNames.ReapWorkerSockets(path, "beutl-"), Throws.Nothing);
    }

    private static void CheckReaping(string folder, string prefix)
    {
        string PathFor(int pid) => Path.Combine(folder, $"{prefix}{pid}-{Guid.NewGuid():N}");
        string stale = PathFor(int.MaxValue);
        string live = PathFor(Environment.ProcessId);
        string file = PathFor(int.MaxValue);
        string link = PathFor(int.MaxValue);
        using var first = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var second = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        first.Bind(new UnixDomainSocketEndPoint(stale));
        second.Bind(new UnixDomainSocketEndPoint(live));
        File.WriteAllText(file, "not a socket");
        File.CreateSymbolicLink(link, live);

        PipeNames.ReapWorkerSockets(folder, prefix);

        Assert.That(PipeNames.Inspect(stale), Is.Null);
        Assert.That(PipeNames.Inspect(live)?.IsSocket, Is.True);
        Assert.That(File.ReadAllText(file), Is.EqualTo("not a socket"));
        Assert.That(new FileInfo(link).LinkTarget, Is.EqualTo(live));
    }

    [Test]
    public void The_limits_are_what_this_system_gives_a_socket_path()
    {
        int limit = SocketPathLimit();

        Assert.DoesNotThrow(() => new UnixDomainSocketEndPoint("/" + new string('s', limit - 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UnixDomainSocketEndPoint("/" + new string('s', limit)));
    }

    [TestCaseSource(nameof(s_names))]
    public void The_name_is_kept_where_its_socket_fits(string name)
    {
        // The temporary folder macOS gives a user is 49 characters: /var/folders/xx/<30 characters>/T/
        string macTemp = "/var/folders/zz/" + new string('x', 30) + "/T/";
        Assert.That(macTemp, Has.Length.EqualTo(49));

        Assert.That(PipeNames.Resolve(name, macTemp, _parent), Is.EqualTo(name));
        Assert.That(PipeNames.Resolve(name, "/tmp/", _parent), Is.EqualTo(name));
        Assert.That(Directory.GetFileSystemEntries(_parent), Is.Empty, "a folder was made though nothing was moved");
    }

    [TestCaseSource(nameof(s_names))]
    public void A_socket_path_at_the_limit_is_kept_and_one_character_more_is_moved(string name)
    {
        int limit = SocketPathLimit();
        int folderLength = limit - RuntimePrefix.Length - name.Length;
        string atLimit = Folder(folderLength);
        string over = Folder(folderLength + 1);
        Assert.That((atLimit + RuntimePrefix + name).Length, Is.EqualTo(limit));

        Assert.That(PipeNames.Resolve(name, atLimit, _parent), Is.EqualTo(name));
        string moved = PipeNames.Resolve(name, over, _parent);
        Assert.That(moved, Is.Not.EqualTo(name));
        Assert.That(Path.IsPathRooted(moved), Is.True);
    }

    [Test]
    public void The_length_of_a_socket_path_is_counted_in_bytes()
    {
        string name = s_names[0];
        // 27 characters of 77 bytes: the whole path is 80 characters, which is under the limit, and 130 bytes, which is over it.
        string folder = "/" + new string('あ', 25) + "/";
        Assert.That(folder.Length + RuntimePrefix.Length + name.Length, Is.LessThan(SocketPathLimit()));

        Assert.That(PipeNames.Resolve(name, folder, _parent), Is.Not.EqualTo(name));
    }

    [TestCaseSource(nameof(s_names))]
    public void A_long_temporary_folder_moves_the_socket_into_a_private_folder_of_the_user(string name)
    {
        string moved = PipeNames.Resolve(name, Folder(70), _parent);

        string folder = Path.Combine(_parent, "beutl-" + UserId);
        Assert.That(moved, Is.EqualTo(Path.Combine(folder, name)));
        Assert.That(PipeNames.Inspect(folder), Is.EqualTo(new PipeNames.UnixEntry(true, UserId, PrivateMode)));
        Assert.That(File.GetUnixFileMode(folder) & PermissionBits, Is.EqualTo(PrivateMode));
    }

    [Test]
    public void The_moved_path_fits_where_the_plain_name_did_not()
    {
        string name = s_names[0];
        string longFolder = Folder(70);

        // The runtime would make this path of the plain name, and no socket can be at it.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new UnixDomainSocketEndPoint(Path.Combine(longFolder, RuntimePrefix) + name)
        );

        // In the real short folder: the one the application uses.
        string moved = PipeNames.Resolve(name, longFolder, "/tmp");
        Assert.DoesNotThrow(() => new UnixDomainSocketEndPoint(moved));
    }

    [Test]
    public void The_same_name_always_gives_the_same_path()
    {
        string name = s_names[2];

        // Two processes that look for the link broker's pipe must come to the same path whatever their temporary folders are.
        Assert.That(
            PipeNames.Resolve(name, Folder(70), _parent),
            Is.EqualTo(PipeNames.Resolve(name, Folder(90), _parent))
        );
    }

    [Test]
    public void A_name_that_is_a_path_is_left_alone()
    {
        const string path = "/run/user/1000/app/net.beditor.Beutl/beutl-install-0";

        Assert.That(PipeNames.Resolve(path, Folder(70), _parent), Is.EqualTo(path));
        Assert.That(Directory.GetFileSystemEntries(_parent), Is.Empty);
    }

    [Test]
    public async Task Pipes_opened_with_the_moved_name_connect()
    {
        string name = "beutl-test-" + Guid.NewGuid().ToString("N");
        string moved = PipeNames.Resolve(name, Folder(70), "/tmp");
        const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

        using var server = new NamedPipeServerStream(moved, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
        using var client = new NamedPipeClientStream(".", moved, PipeDirection.InOut, Options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Task.WhenAll(server.WaitForConnectionAsync(timeout.Token), client.ConnectAsync(timeout.Token));
        await client.WriteAsync(new byte[] { 42 }, timeout.Token);
        byte[] received = new byte[1];
        await server.ReadExactlyAsync(received, timeout.Token);

        Assert.That(received[0], Is.EqualTo(42));
        Assert.That(File.Exists(moved), Is.True, "the socket is where the name says");
        server.Dispose();
        Assert.That(File.Exists(moved), Is.False, "the socket goes with the pipe");
    }

    [Test]
    public void A_name_that_cannot_be_moved_says_why_and_where()
    {
        string name = s_names[0];
        string blocker = Path.Combine(_parent, "blocker");
        File.WriteAllText(blocker, "a file where the short folder's parent should be");

        IOException? error = Assert.Throws<IOException>(() =>
            PipeNames.Resolve(name, Folder(70), Path.Combine(blocker, "x"))
        );

        Assert.That(error!.Message, Does.Contain(name));
        Assert.That(error.Message, Does.Contain(Folder(70)));
    }

    [Test]
    public void A_program_keeps_the_temporary_folder_where_its_socket_fits()
    {
        // The temporary folder macOS gives a user is 49 characters: /var/folders/xx/<30 characters>/T/
        string macTemp = "/var/folders/zz/" + new string('x', 30) + "/T/";

        Assert.That(PipeNames.ShortTemporaryFolderFor(ProgramSocket, macTemp, _parent), Is.Null);
        Assert.That(PipeNames.ShortTemporaryFolderFor(ProgramSocket, "/tmp/", _parent), Is.Null);
        Assert.That(Directory.GetFileSystemEntries(_parent), Is.Empty, "a folder was made though nothing was moved");
    }

    [Test]
    public void The_socket_of_a_program_at_the_limit_is_kept_and_one_character_more_gets_the_short_folder()
    {
        int limit = SocketPathLimit();
        int folderLength = limit - ProgramSocket.Length;
        string atLimit = Folder(folderLength);
        string over = Folder(folderLength + 1);
        Assert.That((atLimit + ProgramSocket).Length, Is.EqualTo(limit));

        Assert.That(PipeNames.ShortTemporaryFolderFor(ProgramSocket, atLimit, _parent), Is.Null);
        Assert.That(
            PipeNames.ShortTemporaryFolderFor(ProgramSocket, over, _parent),
            Is.EqualTo(Path.Combine(_parent, "beutl-" + UserId))
        );
    }

    [Test]
    public void The_short_folder_of_a_program_is_the_private_one_of_the_pipes_and_its_socket_fits_in_it()
    {
        string? folder = PipeNames.ShortTemporaryFolderFor(ProgramSocket, Folder(70), _parent);

        Assert.That(folder, Is.EqualTo(Path.GetDirectoryName(PipeNames.Resolve(s_names[0], Folder(70), _parent))));
        Assert.That(PipeNames.Inspect(folder!), Is.EqualTo(new PipeNames.UnixEntry(true, UserId, PrivateMode)));

        // In the real short folder: the one the application uses.
        string real = PipeNames.ShortTemporaryFolderFor(ProgramSocket, Folder(70), "/tmp")!;
        Assert.DoesNotThrow(() => new UnixDomainSocketEndPoint(Path.Combine(real, ProgramSocket)));
    }

    [Test]
    public void A_program_that_cannot_be_given_the_short_folder_gets_an_error_that_says_why_and_where()
    {
        string blocker = Path.Combine(_parent, "blocker");
        File.WriteAllText(blocker, "a file where the short folder's parent should be");

        IOException? error = Assert.Throws<IOException>(() =>
            PipeNames.ShortTemporaryFolderFor(ProgramSocket, Folder(70), Path.Combine(blocker, "x"))
        );

        Assert.That(error!.Message, Does.Contain(Folder(70) + ProgramSocket));
        Assert.That(error.Message, Does.Contain(Path.Combine(blocker, "x", "beutl-" + UserId)));
    }

    [Test]
    public void A_missing_folder_is_made_private()
    {
        string path = PipeNames.EnsurePrivateFolder(_parent, "f", UserId);

        Assert.That(path, Is.EqualTo(Path.Combine(_parent, "f")));
        Assert.That(PipeNames.Inspect(path), Is.EqualTo(new PipeNames.UnixEntry(true, UserId, PrivateMode)));
    }

    [Test]
    public void A_private_folder_is_used_as_it_is()
    {
        string path = PipeNames.EnsurePrivateFolder(_parent, "f", UserId);
        string kept = Path.Combine(path, "kept");
        File.WriteAllText(kept, "x");

        Assert.That(PipeNames.EnsurePrivateFolder(_parent, "f", UserId), Is.EqualTo(path));
        Assert.That(File.Exists(kept), Is.True);
    }

    [Test]
    public void A_folder_of_the_user_that_others_can_open_is_closed()
    {
        string path = Path.Combine(_parent, "f");
        Directory.CreateDirectory(path);
        File.SetUnixFileMode(path, OpenMode);

        PipeNames.EnsurePrivateFolder(_parent, "f", UserId);

        Assert.That(File.GetUnixFileMode(path) & PermissionBits, Is.EqualTo(PrivateMode));
    }

    [Test]
    public void A_link_of_the_user_is_replaced_by_a_folder_and_what_it_pointed_to_is_left()
    {
        string target = Path.Combine(_root, "target");
        Directory.CreateDirectory(target);
        File.SetUnixFileMode(target, OpenMode);
        string marker = Path.Combine(target, "marker");
        File.WriteAllText(marker, "x");
        string path = Path.Combine(_parent, "f");
        File.CreateSymbolicLink(path, target);

        PipeNames.EnsurePrivateFolder(_parent, "f", UserId);

        Assert.That(
            PipeNames.Inspect(path),
            Is.EqualTo(new PipeNames.UnixEntry(true, UserId, PrivateMode)),
            "the link is still there"
        );
        Assert.That(File.Exists(marker), Is.True, "what the link pointed to was removed");
        Assert.That(
            File.GetUnixFileMode(target) & PermissionBits,
            Is.EqualTo(OpenMode),
            "what the link pointed to was changed"
        );
    }

    [Test]
    public void A_file_of_the_user_in_its_place_is_replaced_by_a_folder()
    {
        string path = Path.Combine(_parent, "f");
        File.WriteAllText(path, "x");

        PipeNames.EnsurePrivateFolder(_parent, "f", UserId);

        Assert.That(PipeNames.Inspect(path), Is.EqualTo(new PipeNames.UnixEntry(true, UserId, PrivateMode)));
    }

    [Test]
    public void A_folder_of_another_user_is_refused_and_left_as_it_is()
    {
        string path = Path.Combine(_parent, "f");
        Directory.CreateDirectory(path);
        File.SetUnixFileMode(path, OpenMode);

        // The folder is this user's, so to anyone with another id it is another user's.
        IOException? error = Assert.Throws<IOException>(() => PipeNames.EnsurePrivateFolder(_parent, "f", UserId + 1));

        Assert.That(error!.Message, Does.Contain(path));
        Assert.That(
            File.GetUnixFileMode(path) & PermissionBits,
            Is.EqualTo(OpenMode),
            "a folder of another user was changed"
        );
    }

    [Test]
    public void A_link_of_another_user_is_refused_and_not_removed()
    {
        string target = Path.Combine(_root, "target");
        Directory.CreateDirectory(target);
        string path = Path.Combine(_parent, "f");
        File.CreateSymbolicLink(path, target);

        Assert.Throws<IOException>(() => PipeNames.EnsurePrivateFolder(_parent, "f", UserId + 1));

        Assert.That(new DirectoryInfo(path).LinkTarget, Is.EqualTo(target), "a link of another user was removed");
    }

    [Test]
    public void Folders_made_at_once_are_one_private_folder()
    {
        for (int round = 0; round < 5; round++)
        {
            string name = "f" + round;
            string[] paths = new string[16];

            Parallel.For(0, paths.Length, i => paths[i] = PipeNames.EnsurePrivateFolder(_parent, name, UserId));

            Assert.That(paths, Is.All.EqualTo(Path.Combine(_parent, name)));
            Assert.That(PipeNames.Inspect(paths[0]), Is.EqualTo(new PipeNames.UnixEntry(true, UserId, PrivateMode)));
        }
    }

    [Test]
    public async Task The_user_and_what_a_path_is_are_what_the_system_says()
    {
        var info = new ProcessStartInfo("/usr/bin/id") { RedirectStandardOutput = true };
        info.ArgumentList.Add("-u");
        using Process id = Process.Start(info)!;
        uint expected = uint.Parse((await id.StandardOutput.ReadToEndAsync()).Trim());
        await id.WaitForExitAsync();

        string folder = Path.Combine(_parent, "folder");
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, (UnixFileMode)0x1E8); // 0750
        string file = Path.Combine(_parent, "file");
        File.WriteAllText(file, "x");
        File.SetUnixFileMode(file, (UnixFileMode)0x1A0); // 0640
        string link = Path.Combine(_parent, "link");
        File.CreateSymbolicLink(link, folder);

        // The root of the file system is a folder of the system's, whoever looks.
        PipeNames.UnixEntry? root = PipeNames.Inspect("/");

        Assert.Multiple(() =>
        {
            Assert.That(UserId, Is.EqualTo(expected));
            Assert.That(
                PipeNames.Inspect(folder),
                Is.EqualTo(new PipeNames.UnixEntry(true, expected, (UnixFileMode)0x1E8))
            );
            Assert.That(
                PipeNames.Inspect(file),
                Is.EqualTo(new PipeNames.UnixEntry(false, expected, (UnixFileMode)0x1A0))
            );
            Assert.That(PipeNames.Inspect(link)?.IsDirectory, Is.False, "a link was followed");
            Assert.That(PipeNames.Inspect(Path.Combine(_parent, "missing")), Is.Null);
            Assert.That(root?.IsDirectory, Is.True);
            Assert.That(root?.Owner, Is.EqualTo(0u));
        });
    }
}
