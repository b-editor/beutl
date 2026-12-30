using Beutl.Editor.Services.Captions;

namespace Beutl.UnitTests.Editor.Services.Captions;

[TestFixture]
public class CaptionTextWrapperTests
{
    [TestCase(11, 2, "Hello world again", "Hello world\nagain")] // At a word boundary
    [TestCase(3, 2, "日本語字幕", "日本語\n字幕")] // Unbroken text is not truncated
    [TestCase(3, 2, "A😀B😀C", "A😀B\n😀C")] // Not inside a surrogate pair
    [TestCase(20, 3, "first\r\n\rsecond", "first\n\nsecond")] // Line endings are normalized and a blank line stays
    public void Wrap_BreaksLines(int maximumLineLength, int maximumLineCount, string text, string expected)
    {
        var constraints = new CaptionTextConstraints(maximumLineLength, maximumLineCount);

        string result = CaptionTextWrapper.Wrap(text, constraints);

        Assert.That(result, Is.EqualTo(expected));
    }
}
