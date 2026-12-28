using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

public sealed class RemoteHandshakeTests
{
    [Test]
    public void BothSidesDeriveTheSameKeys()
    {
        using var host = RemoteIdentity.Create();
        using var client = RemoteIdentity.Create();
        var (hello, state) = RemoteHandshake.CreateHello(client, host.PublicKey);
        var (welcome, hostCipher) = RemoteHandshake.AcceptHello(host, client.PublicKey, hello);
        using var clientCipher = RemoteHandshake.CompleteClient(state, welcome);
        using (hostCipher)
        using (state)
        {
            var toHost = clientCipher.Seal(new RemoteAckMessage(7));
            var toClient = hostCipher.Seal(new RemoteCloseMessage("bye"));

            Assert.That(hostCipher.Open(toHost), Is.EqualTo(new RemoteAckMessage(7)));
            Assert.That(clientCipher.Open(toClient), Is.EqualTo(new RemoteCloseMessage("bye")));
        }
    }

    [Test]
    public void BothSidesShowTheSameCodeUnlessSomeoneIsBetweenThem()
    {
        using var host = RemoteIdentity.Create();
        using var client = RemoteIdentity.Create();
        using var between = RemoteIdentity.Create();

        var (atClient, atHost) = Codes(client, host);
        Assert.That(atClient, Is.EqualTo(atHost));
        Assert.That(atClient, Does.Match("^([0-9A-HJKMNP-TV-Z]{4} ){3}[0-9A-HJKMNP-TV-Z]{4}$"));
        Assert.That(Codes(client, host).Client, Is.Not.EqualTo(atClient), "every connection has its own code");

        // The one between runs a handshake with each side, so the two people see different codes.
        Assert.That(Codes(client, between).Client, Is.Not.EqualTo(Codes(between, host).Host));

        static (string Client, string Host) Codes(RemoteIdentity client, RemoteIdentity host)
        {
            var (hello, state) = RemoteHandshake.CreateHello(client, host.PublicKey);
            var (welcome, hostCipher) = RemoteHandshake.AcceptHello(host, client.PublicKey, hello);
            using (state)
            using (hostCipher)
            using (var clientCipher = RemoteHandshake.CompleteClient(state, welcome))
                return (clientCipher.VerificationCode, hostCipher.VerificationCode);
        }
    }

    [Test]
    public void TheCodeIsTheStartOfTheHashInBase32()
    {
        // SHA-256("beutl-remote/1 code" || 0x00 || 32 zero bytes), its first 80 bits in groups of five.
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            [.. System.Text.Encoding.UTF8.GetBytes("beutl-remote/1 code"), 0, .. new byte[32]]);
        string bits = string.Concat(hash.Take(10).Select(value => Convert.ToString(value, 2).PadLeft(8, '0')));
        string expected = string.Join(' ', bits.Chunk(5)
            .Select(five => "0123456789ABCDEFGHJKMNPQRSTVWXYZ"[Convert.ToInt32(new string(five), 2)])
            .Chunk(4).Select(four => new string(four)));

        Assert.That(RemoteHandshake.VerificationCode(new byte[32]), Is.EqualTo(expected));
    }

    [Test]
    public void AHostWithoutThePrivateKeyCannotReadOrWrite()
    {
        // An impostor relays the client's hello but answers with its own keys while the client expects the real host.
        using var host = RemoteIdentity.Create();
        using var impostor = RemoteIdentity.Create();
        using var client = RemoteIdentity.Create();
        var (hello, state) = RemoteHandshake.CreateHello(client, host.PublicKey);
        var (welcome, impostorCipher) = RemoteHandshake.AcceptHello(impostor, client.PublicKey, hello);
        using var clientCipher = RemoteHandshake.CompleteClient(state, welcome);
        using (impostorCipher)
        using (state)
        {
            Assert.Throws<RemoteProtocolException>(() => clientCipher.Open(impostorCipher.Seal(new RemoteAckMessage(1))));
            Assert.Throws<RemoteProtocolException>(() => impostorCipher.Open(clientCipher.Seal(new RemoteAckMessage(1))));
        }
    }

    [Test]
    public void AClientWithoutThePrivateKeyCannotPassForAnother()
    {
        // The hello names a trusted key, but the sender holds a different private key.
        using var host = RemoteIdentity.Create();
        using var trusted = RemoteIdentity.Create();
        using var attacker = RemoteIdentity.Create();
        var (hello, state) = RemoteHandshake.CreateHello(attacker, host.PublicKey);
        var (welcome, hostCipher) = RemoteHandshake.AcceptHello(host, trusted.PublicKey, hello with { From = trusted.PublicKey.Value });
        using var attackerCipher = RemoteHandshake.CompleteClient(state, welcome);
        using (hostCipher)
        using (state)
        {
            Assert.Throws<RemoteProtocolException>(() => hostCipher.Open(attackerCipher.Seal(new RemoteOpenMessage())));
        }
    }

    [Test]
    public void TamperedReplayedAndSkippedFramesAreRefused()
    {
        using var host = RemoteIdentity.Create();
        using var client = RemoteIdentity.Create();
        var (hello, state) = RemoteHandshake.CreateHello(client, host.PublicKey);
        var (welcome, hostCipher) = RemoteHandshake.AcceptHello(host, client.PublicKey, hello);
        using var clientCipher = RemoteHandshake.CompleteClient(state, welcome);
        using (hostCipher)
        using (state)
        {
            var first = clientCipher.Seal(new RemoteAckMessage(1));
            byte[] data = Base64Url.DecodeFromChars(first.Data);
            data[0] ^= 1;
            Assert.Throws<RemoteProtocolException>(() => hostCipher.Open(first with { Data = Base64Url.EncodeToString(data) }));

            Assert.That(hostCipher.Open(first), Is.EqualTo(new RemoteAckMessage(1)));
            Assert.Throws<RemoteProtocolException>(() => hostCipher.Open(first), "a replay");

            clientCipher.Seal(new RemoteAckMessage(2));
            var third = clientCipher.Seal(new RemoteAckMessage(3));
            Assert.Throws<RemoteProtocolException>(() => hostCipher.Open(third), "a skipped frame");
        }
    }

    [Test]
    public void FramesUseTheDocumentedNames()
    {
        using var host = RemoteIdentity.Create();
        using var client = RemoteIdentity.Create();
        var (hello, state) = RemoteHandshake.CreateHello(client, host.PublicKey);
        state.Dispose();

        var json = JsonNode.Parse(JsonSerializer.Serialize<RemoteFrame>(hello, RemoteJson.Options))!.AsObject();
        Assert.That(json.Select(pair => pair.Key), Is.EqualTo(new[] { "type", "version", "from", "to", "ephemeral", "nonce" }));
        Assert.That(json["type"]!.GetValue<string>(), Is.EqualTo("hello"));

        string reject = JsonSerializer.Serialize<RemoteFrame>(new RemoteRejectFrame(RemoteRejectReason.ApprovalRequired), RemoteJson.Options);
        Assert.That(reject, Is.EqualTo("""{"type":"reject","reason":"approval-required"}"""));
        string controlOff = JsonSerializer.Serialize<RemoteFrame>(new RemoteRejectFrame(RemoteRejectReason.ControlOff), RemoteJson.Options);
        Assert.That(controlOff, Is.EqualTo("""{"type":"reject","reason":"control-off"}"""));
    }

    [Test]
    public void TheDiscriminatorMayComeAnywhere()
    {
        var frame = RemoteFrames.Parse("""{"counter":0,"data":"AA","type":"sealed"}""");

        Assert.That(frame, Is.EqualTo(new RemoteSealedFrame(0, "AA")));
    }

    [TestCase("""{"type":"sealed","data":"AA"}""")]
    [TestCase("""{"type":"teleport"}""")]
    [TestCase("""{"type":"hello","version":1}""")]
    [TestCase("[]")]
    public void MalformedFramesAreRefused(string text)
    {
        Assert.Throws<RemoteProtocolException>(() => RemoteFrames.Parse(text));
    }
}
