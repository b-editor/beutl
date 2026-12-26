using Beutl.Extensions.FFmpeg;
using Microsoft.Extensions.Logging;

namespace Beutl.UnitTests.Extensions.FFmpeg;

public class FFmpegWorkerLogPumpTests
{
    [TestCase("[error] cannot open input", LogLevel.Warning, "[error] cannot open input")]
    [TestCase(
        "[mov,mp4,m4a,3gp,3g2,mj2 @ 0x78175ec000] [error] moov atom not found",
        LogLevel.Warning,
        "[mov,mp4,m4a,3gp,3g2,mj2] [error] moov atom not found"
    )]
    [TestCase("[h264 @ 0x123] [warning] invalid packet", LogLevel.Warning, "[h264] [warning] invalid packet")]
    [TestCase(
        "[parent @ 0x123] [aac @ 0x456] [fatal] decode failed",
        LogLevel.Critical,
        "[parent] [aac] [fatal] decode failed"
    )]
    [TestCase("[panic] allocation failed", LogLevel.Critical, "[panic] allocation failed")]
    [TestCase("[info] stream info", LogLevel.Information, "[info] stream info")]
    [TestCase("[debug] probing", LogLevel.Debug, "[debug] probing")]
    [TestCase("[verbose] format details", LogLevel.Trace, "[verbose] format details")]
    [TestCase("[trace] index entry", LogLevel.Trace, "[trace] index entry")]
    [TestCase("unclassified output", LogLevel.Warning, "unclassified output")]
    [TestCase(
        "message containing [error] is not a level tag",
        LogLevel.Warning,
        "message containing [error] is not a level tag"
    )]
    [TestCase("[unfinished", LogLevel.Warning, "[unfinished")]
    public void NativeStderrNormalizesPointerAddressesAndMapsSeverity(
        string message,
        LogLevel expectedLevel,
        string expectedMessage
    )
    {
        Assert.That(FFmpegWorkerLogPump.ParseLevel("stderr", message), Is.EqualTo((expectedLevel, expectedMessage)));
    }

    [Test]
    public void ManagedMessagesKeepTheirEscapingAndUntaggedStdoutUsesInformation()
    {
        Assert.That(
            FFmpegWorkerLogPump.ParseLevel("stdout", "[ffmpeg:Error] first\\nsecond\\\\path"),
            Is.EqualTo((LogLevel.Error, "first\nsecond\\path"))
        );
        Assert.That(
            FFmpegWorkerLogPump.ParseLevel("stdout", "[error] ordinary stdout"),
            Is.EqualTo((LogLevel.Information, "[error] ordinary stdout"))
        );
    }
}
