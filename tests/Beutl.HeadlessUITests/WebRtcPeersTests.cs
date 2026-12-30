using System.Security.Cryptography;
using Beutl.RemoteControl;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// Both ends of a real connection on this computer.
public sealed class WebRtcPeersTests
{
    private readonly WebRtcPeers _peers = new() { Servers = [] };
    private CancellationTokenSource _hang = null!;

    [SetUp]
    public void SetUp() => _hang = new CancellationTokenSource(TestLimits.Hang);

    [TearDown]
    public void TearDown() => _hang.Dispose();

    private async Task<(Stream First, Stream Second)> ConnectAsync()
    {
        IRemotePeer first = await _peers.OfferAsync(_hang.Token), second = await _peers.AnswerAsync(first.Description, _hang.Token);
        Task<Stream> answering = second.ConnectAsync(answer: null, _hang.Token);
        return (await first.ConnectAsync(second.Description, _hang.Token), await answering);
    }

    private static byte[] CreateBytes(int size)
    {
        byte[] bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        return bytes;
    }

    [Test]
    public async Task What_is_written_on_one_computer_is_read_on_the_other()
    {
        (Stream first, Stream second) = await ConnectAsync();
        await using (first)
        await using (second)
        {
            // More than all of the buffers hold.
            byte[] there = CreateBytes(24 * 1024 * 1024), back = CreateBytes(12 * 1024 * 1024 + 1);
            Task[] writing = [first.WriteAsync(there, _hang.Token).AsTask(), second.WriteAsync(back, _hang.Token).AsTask()];
            Task<byte[]>[] reading = [ReadAsync(second, there.Length), ReadAsync(first, back.Length)];
            byte[][] arrived = await Task.WhenAll(reading);
            await Task.WhenAll(writing);
            Assert.That(SHA256.HashData(arrived[0]), Is.EqualTo(SHA256.HashData(there)));
            Assert.That(SHA256.HashData(arrived[1]), Is.EqualTo(SHA256.HashData(back)));
        }

        async Task<byte[]> ReadAsync(Stream stream, int length)
        {
            byte[] bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, _hang.Token);
            return bytes;
        }
    }

    // Otherwise a fast computer would fill the memory of a slow one.
    [Test]
    public async Task A_computer_that_does_not_read_makes_the_other_one_wait()
    {
        (Stream first, Stream second) = await ConnectAsync();
        await using (first)
        await using (second)
        {
            byte[] bytes = CreateBytes(40 * 1024 * 1024);
            Task writing = first.WriteAsync(bytes, _hang.Token).AsTask();
            await Task.WhenAny(writing, Task.Delay(500));
            Assert.That(writing.IsCompleted, Is.False);

            await second.ReadExactlyAsync(new byte[bytes.Length], _hang.Token);
            await writing;
        }
    }

    [Test]
    public async Task When_one_computer_ends_it_the_other_one_notices([Values] bool isReading)
    {
        (Stream first, Stream second) = await ConnectAsync();
        await using (first)
        {
            byte[] bytes = CreateBytes(isReading ? 100 : 40 * 1024 * 1024);
            Task writing = first.WriteAsync(bytes, _hang.Token).AsTask();
            if (isReading)
            {
                await writing;
                await second.ReadExactlyAsync(new byte[bytes.Length], _hang.Token);
                Task<int> reading = first.ReadAsync(new byte[1], _hang.Token).AsTask();
                await second.DisposeAsync();
                Assert.That(await reading, Is.Zero);
            }
            else
            {
                await second.DisposeAsync();
                await Assert.ThrowsAsync<IOException>(() => writing);
            }
        }
    }

    [Test]
    public async Task What_is_no_description_is_refused()
    {
        await Assert.ThrowsAsync<IOException>(() => _peers.AnswerAsync("nonsense", _hang.Token));
        await using IRemotePeer first = await _peers.OfferAsync(_hang.Token);
        await Assert.ThrowsAsync<IOException>(() => first.ConnectAsync("nonsense", _hang.Token));
    }

    [Test]
    public async Task Nobody_waits_for_a_computer_that_does_not_answer()
    {
        await using IRemotePeer first = await _peers.OfferAsync(_hang.Token), second = await _peers.OfferAsync(_hang.Token);
        using var ending = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.CatchAsync<OperationCanceledException>(() => first.ConnectAsync(null, ending.Token));
    }
}
