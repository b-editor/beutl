using Beutl.AgentToolkit.Live;

namespace Beutl.AgentToolkit.Tests.Live;

public sealed class AgentOriginHeadersTests
{
    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void Missing_or_blank_client_names_are_not_sent(string? value)
    {
        Assert.That(AgentHostPeerClient.SanitizeHeaderValue(value), Is.Null);
    }

    [Test]
    public void A_client_name_keeps_one_line_and_drops_control_characters()
    {
        Assert.That(AgentHostPeerClient.SanitizeHeaderValue(" Claude\r\nDesktop\u0000 "),
            Is.EqualTo("Claude Desktop"));
    }

    [Test]
    public void A_client_name_drops_c1_control_characters_and_non_ascii_characters()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AgentHostPeerClient.SanitizeHeaderValue("Claude\u0085Desktop"), Is.EqualTo("ClaudeDesktop"));
            Assert.That(AgentHostPeerClient.SanitizeHeaderValue("Claude\u009BDesktop"), Is.EqualTo("ClaudeDesktop"));
            Assert.That(AgentHostPeerClient.SanitizeHeaderValue("Claude\u00E9"), Is.EqualTo("Claude"));
            Assert.That(AgentHostPeerClient.SanitizeHeaderValue("\u0085\u00E9"), Is.Null);
        });
    }

    [Test]
    public void A_client_name_is_capped_so_the_header_stays_sendable()
    {
        string? sanitized = AgentHostPeerClient.SanitizeHeaderValue(new string('a', 500));

        Assert.That(sanitized, Has.Length.EqualTo(128));
    }
}
