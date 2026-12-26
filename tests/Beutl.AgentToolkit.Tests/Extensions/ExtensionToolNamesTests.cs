using Beutl.AgentToolkit.Extensions;

namespace Beutl.AgentToolkit.Tests.Extensions;

public sealed class ExtensionToolNamesTests
{
    [TestCase("Vendor.Voice", "Name", "Vendor.Voice")]
    [TestCase("Vendor.Voice-2_x", null, "Vendor.Voice-2_x")]
    [TestCase(null, "VoiceTools", "VoiceTools")]
    [TestCase("  ", "VoiceTools", "VoiceTools")]
    [TestCase(null, null, nameof(ExtensionToolNamesTests))]
    [TestCase("Vendor Voice/1", null, "Vendor_Voice_1")]
    [TestCase("\u30dc\u30a4\u30b9.Tools", null, "___.Tools")]
    public void The_prefix_is_the_package_id_or_the_extension_name_in_the_characters_a_tool_name_allows(
        string? packageId,
        string? extensionName,
        string expected
    )
    {
        Assert.That(
            ExtensionToolNames.CreatePrefix(packageId, extensionName, typeof(ExtensionToolNamesTests)),
            Is.EqualTo(expected)
        );
    }

    [Test]
    public void A_declared_name_is_listed_after_the_prefix()
    {
        Assert.That(ExtensionToolNames.Compose("Vendor.Voice", "speak"), Is.EqualTo("Vendor.Voice.speak"));
    }

    // Names written as the old guidance said, with a prefix of the extension's own, are not given the prefix twice.
    [Test]
    public void A_declared_name_that_already_starts_with_the_prefix_is_listed_as_it_is()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                ExtensionToolNames.Compose("Vendor.Voice", "Vendor.Voice.speak"),
                Is.EqualTo("Vendor.Voice.speak")
            );
            // Only the prefix and a dot count: neither a longer word, another case, nor the prefix alone carries it.
            Assert.That(
                ExtensionToolNames.Compose("Vendor", "VendorVoice.speak"),
                Is.EqualTo("Vendor.VendorVoice.speak")
            );
            Assert.That(ExtensionToolNames.Compose("Vendor", "vendor.speak"), Is.EqualTo("Vendor.vendor.speak"));
            Assert.That(ExtensionToolNames.Compose("Vendor", "Vendor"), Is.EqualTo("Vendor.Vendor"));
        });
    }

    [Test]
    public void A_name_is_listed_only_when_it_fits_in_128_characters()
    {
        string prefix = new('p', 100);
        Assert.Multiple(() =>
        {
            Assert.That(ExtensionToolNames.Compose(prefix, new string('n', 27)), Has.Length.EqualTo(128));
            Assert.That(ExtensionToolNames.Compose(prefix, new string('n', 28)), Is.Null);
        });
    }

    [Test]
    public void The_capabilities_line_is_one_short_line()
    {
        string tooLong = new('a', 400);
        Assert.Multiple(() =>
        {
            Assert.That(ExtensionToolNames.NormalizeCapabilities(null), Is.Null);
            Assert.That(ExtensionToolNames.NormalizeCapabilities(" \r\n "), Is.Null);
            Assert.That(
                ExtensionToolNames.NormalizeCapabilities("  Speaks\r\n the   text.\n"),
                Is.EqualTo("Speaks the text.")
            );
            string cut = ExtensionToolNames.NormalizeCapabilities(tooLong)!;
            Assert.That(cut, Has.Length.EqualTo(ExtensionToolNames.MaxCapabilitiesLength));
            Assert.That(cut, Does.EndWith("\u2026"));
        });
    }
}
