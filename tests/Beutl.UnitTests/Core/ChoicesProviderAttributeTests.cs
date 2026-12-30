namespace Beutl.UnitTests.Core;

public class ChoicesProviderAttributeTests
{
    private sealed class NotAProvider;

    [Test]
    public void Constructor_NonProvider_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ChoicesProviderAttribute(typeof(NotAProvider)));
    }
}
