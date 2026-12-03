using Beutl.AgentToolkit.Common;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Common;

public class ToolResultExtensionsTests
{
    // The agent and the user read the text as it is, so Japanese is not written as \uXXXX escapes.
    [Test]
    public void NonAsciiText_IsWrittenUnescaped()
    {
        CallToolResult result = ToolResult<string>.Success("字幕「こんにちは」　全角😀").ToCallToolResult();

        string text = ((TextContentBlock)result.Content[0]).Text;
        Assert.That(text, Does.Contain("字幕「こんにちは」　全角😀"));
        Assert.That(text, Does.Not.Contain("\\u"));
    }
}
