using Beutl.Services;

namespace Beutl.UnitTests.Services;

/// <summary>
/// The link broker where the temporary folder is too long for a socket's path (#5822): on Unix its pipe is the socket
/// <c>&lt;temporary folder&gt;/CoreFxPipe_&lt;name&gt;</c>, and macOS and Linux refuse a path of 104 or 108 bytes.
/// </summary>
[TestFixture]
public sealed class PackageLinkBrokerLongTemporaryFolderTests
{
    [Test]
    public async Task The_broker_owns_its_pipe_and_takes_links_where_the_temporary_folder_is_too_long_for_a_socket()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows pipes are not sockets, and have no path.");
        }

        string folder = Path.Combine(
            Path.GetTempPath(),
            "bt-long-" + Guid.NewGuid().ToString("N")[..8] + "-" + new string('x', 60)
        );
        Directory.CreateDirectory(folder);
        try
        {
            // A process of its own: .NET reads the temporary folder once, so only a process that starts with a long one is in the
            // situation of an application whose TMPDIR is long.
            await TestWorkerProgram.RunAsync(
                start => start.Environment["TMPDIR"] = folder,
                TestWorkerProgram.PackageLinkBrokerWorkerArgument
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    internal static async Task RunWorkerAsync()
    {
        string pipe = PackageLinkBroker.PipeName;
        if (!Path.IsPathRooted(pipe))
        {
            throw new InvalidOperationException(
                $"The pipe '{pipe}' is a name, so its socket is in the long temporary folder."
            );
        }

        try
        {
            using PackageLinkBroker broker = PackageLinkBroker.TryCreate()
                ?? throw new InvalidOperationException("The broker could not be made at its own pipe.");
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            broker.SetHandler(uri => received.TrySetResult(uri));

            const string Link = "beutl://install?package=Sample";
            if (!await PackageLinkBroker.TryForwardAsync(Link))
            {
                throw new InvalidOperationException("The link was not taken by the broker that owns the pipe.");
            }

            string delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (delivered != Link)
            {
                throw new InvalidOperationException($"The broker was given '{delivered}' instead of the link.");
            }

            using PackageLinkBroker? second = PackageLinkBroker.TryCreate();
            if (second is not null)
            {
                throw new InvalidOperationException("A second start made a broker at the pipe of the first.");
            }
        }
        finally
        {
            // The lock file stays by design, so that its ownership cannot be split; this pipe belongs to the test.
            File.Delete(pipe + ".lock");
        }
    }
}
