using System.Net;

namespace Beutl.UnitTests.Core.RuntimeComponents;

// Stands in for the servers that installations download from. It counts what it was asked for.
internal sealed class FakeServer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    private readonly List<string> _requests = [];

    public FakeServer(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : this((request, _) => Task.FromResult(respond(request)))
    {
    }

    public string[] Requests
    {
        get
        {
            lock (_requests)
                return [.. _requests];
        }
    }

    public static HttpResponseMessage Ok(byte[] content) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    public static HttpResponseMessage Ok(Stream content) => new(HttpStatusCode.OK) { Content = new StreamContent(content) };

    // What a server that knows ranges answers to a request for the rest of a file.
    public static HttpResponseMessage Rest(Stream content) => new(HttpStatusCode.PartialContent) { Content = new StreamContent(content) };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_requests)
            _requests.Add(request.RequestUri!.AbsoluteUri);
        return respond(request, cancellationToken);
    }

    // One server answers several installations, each of which disposes its client.
    protected override void Dispose(bool disposing)
    {
    }
}

// Sends the first byte, and the rest once then has completed: what it returns, or what it throws.
internal sealed class HeldStream(byte[] content, Task then) : MemoryStream(content)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Position == 0)
            return Read(buffer.Span[..1]);
        await then.WaitAsync(cancellationToken);
        return Read(buffer.Span);
    }
}
