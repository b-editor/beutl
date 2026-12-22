using Beutl.ViewModels.Tools;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class PortableFileNameTests
{
    [TestCase("CON.tar.gz", "_CON.tar.gz")]
    [TestCase("conin$.txt", "_conin$.txt")]
    [TestCase("COM¹", "_COM¹")]
    [TestCase("aux .log", "_aux .log")]
    [TestCase("a<b>.txt", "a_b_.txt")]
    [TestCase("report.CON.txt", "report.CON.txt")]
    public void A_cloud_transfer_name_avoids_every_name_windows_reserves(string name, string expected)
        => Assert.That(CloudStorageViewModel.SafeTransferName(name), Is.EqualTo(expected));
}
