using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;
using Moq;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class BrowserMediaDownloadTests
{
    [TestCase(null, null)]
    [TestCase(null, (int)BrowserReferrerPolicy.Origin)]
    [TestCase("", null)]
    [TestCase("", (int)BrowserReferrerPolicy.SameOrigin)]
    [TestCase("unknown, other", null)]
    [TestCase("unknown, other", (int)BrowserReferrerPolicy.NoReferrer)]
    [TestCase("never", null)]
    [TestCase("never", (int)BrowserReferrerPolicy.SameOrigin)]
    public void UnrecognizedReferrerPolicyHeadersPreserveTheGivenPolicy(string? value, int? policyValue)
    {
        var policy = (BrowserReferrerPolicy?)policyValue;
        Assert.That(BrowserMediaDownload.ParseReferrerPolicyHeader(value, policy), Is.EqualTo(policy));
    }

    [TestCase("no-referrer", (int)BrowserReferrerPolicy.NoReferrer)]
    [TestCase("same-origin", (int)BrowserReferrerPolicy.SameOrigin)]
    [TestCase("origin", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("strict-origin", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("origin-when-cross-origin", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("strict-origin-when-cross-origin", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("no-referrer-when-downgrade", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("unsafe-url", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("  NO-REFERRER\t", (int)BrowserReferrerPolicy.NoReferrer)]
    [TestCase("\tSaMe-OrIgIn ", (int)BrowserReferrerPolicy.SameOrigin)]
    [TestCase("no-referrer, same-origin", (int)BrowserReferrerPolicy.SameOrigin)]
    [TestCase("same-origin, no-referrer", (int)BrowserReferrerPolicy.NoReferrer)]
    [TestCase("no-referrer, unknown", (int)BrowserReferrerPolicy.NoReferrer)]
    public void ReferrerPolicyHeadersUseTheLastRecognizedToken(string value, int expectedValue)
    {
        var expected = (BrowserReferrerPolicy)expectedValue;
        Assert.That(BrowserMediaDownload.ParseReferrerPolicyHeader(value), Is.EqualTo(expected));
    }

    [Test]
    public async Task PartialContentCannotBePublishedAsACompleteDownload()
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        using var client = new HttpClient(new PartialContentHandler());
        var downloader = new BrowserMediaDownload(client);
        await Assert.ThrowsAsync<IOException>(async () =>
            await downloader.DownloadAsync(new Uri("https://files.example/Morning.mp3"), directory, null, null, default)
        );
        Assert.That(Directory.Exists(directory), Is.False);
    }

    [Test]
    public void TheZoneIdentifierNamesWhereAFileCameFrom()
    {
        string zone = BrowserDownloadProvenance.FormatZoneIdentifier(
            new Uri("https://files.example/a b.zip?x=1#part"),
            new Uri("https://page.example/list#top")
        );

        Assert.That(
            zone,
            Is.EqualTo(
                "[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://page.example/list\r\nHostUrl=https://files.example/a%20b.zip?x=1\r\n"
            )
        );
    }

    [Test]
    public void AFileWithNoAddressOfItsOwnIsStillFromTheInternet()
    {
        const string Expected = "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=about:internet\r\n";

        Assert.Multiple(() =>
        {
            Assert.That(BrowserDownloadProvenance.FormatZoneIdentifier(null, null), Is.EqualTo(Expected));
            Assert.That(
                BrowserDownloadProvenance.FormatZoneIdentifier(new Uri("blob:https://page.example/1"), null),
                Is.EqualTo(Expected)
            );
            Assert.That(
                BrowserDownloadProvenance.FormatZoneIdentifier(
                    new Uri("https://user:secret@files.example/a.zip"),
                    null
                ),
                Is.EqualTo(Expected),
                "A sign-in is not written down."
            );
        });
    }

    [Test]
    public void TheZoneIdentifierStaysAsciiForAnInternationalAddress()
    {
        string zone = BrowserDownloadProvenance.FormatZoneIdentifier(new Uri("https://例え.example/音.zip"), null);

        Assert.That(zone, Does.Contain("HostUrl=https://xn--r8jz45g.example/%E9%9F%B3.zip"));
    }

    [Test]
    public void TheQuarantineValueNamesTheTimeAndTheProgram()
    {
        Assert.That(
            BrowserDownloadProvenance.FormatQuarantine(DateTimeOffset.FromUnixTimeSeconds(0x6ae9b771)),
            Is.EqualTo("0081;6ae9b771;Beutl;")
        );
    }

    [Test]
    public async Task ADownloadCarriesTheOperatingSystemsMarkOfItsOrigin()
    {
        AssumeTheOperatingSystemHasAMark();
        using var temporary = new TemporaryDirectory();
        using var client = new HttpClient(new MediaHandler());
        var downloader = new BrowserMediaDownload(client);

        string saved = await downloader.DownloadAsync(
            new Uri("https://files.example/Morning.mp4"),
            temporary.Path,
            null,
            null,
            CancellationToken.None,
            referrer: new Uri("https://page.example/list")
        );

        string mark = ReadMark(saved);
        if (OperatingSystem.IsWindows())
        {
            Assert.Multiple(() =>
            {
                Assert.That(mark, Does.Contain("ZoneId=3"));
                Assert.That(mark, Does.Contain("HostUrl=https://files.example/Morning.mp4"));
                Assert.That(mark, Does.Contain("ReferrerUrl=https://page.example/list"));
            });
        }
        else
        {
            Assert.That(mark, Does.Contain(";Beutl;"));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnEnginesTransferCarriesTheMarkOncePublished(bool generated)
    {
        AssumeTheOperatingSystemHasAMark();
        using var temporary = new TemporaryDirectory();
        Directory.CreateDirectory(temporary.Path);
        string staged = Path.Combine(temporary.Path, "response");
        await File.WriteAllBytesAsync(staged, [1, 2, 3, 4]);

        string saved = await BrowserMediaDownload.PublishNativeFileAsync(
            staged,
            temporary.Path,
            "Morning.bin",
            generated,
            null,
            CancellationToken.None,
            new Uri("https://files.example/Morning.bin")
        );

        Assert.That(ReadMark(saved), Is.Not.Empty);
    }

    [Test]
    public void AMarkTheEngineAlreadyWroteStays()
    {
        AssumeTheOperatingSystemHasAMark();
        using var temporary = new TemporaryDirectory();
        Directory.CreateDirectory(temporary.Path);
        string path = Path.Combine(temporary.Path, "Morning.bin");
        File.WriteAllBytes(path, [1]);
        WriteMark(path, "engine");

        BrowserDownloadProvenance.Mark(path, new Uri("https://files.example/Morning.bin"));

        Assert.That(ReadMark(path).Trim(), Is.EqualTo("engine"));
    }

    [Test]
    public void AFileThatCannotBeMarkedIsNoFailure()
    {
        using var temporary = new TemporaryDirectory();

        Assert.DoesNotThrow(() =>
            BrowserDownloadProvenance.Mark(Path.Combine(temporary.Path, "missing", "Morning.bin"), null)
        );
    }

    private static void AssumeTheOperatingSystemHasAMark() =>
        Assume.That(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "Linux has no mark for a download.");

    private static void WriteMark(string path, string value)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path + ":Zone.Identifier", value);
            return;
        }

        using var process = Process.Start("xattr", ["-w", "com.apple.quarantine", value, path]);
        process.WaitForExit();
    }

    private static string ReadMark(string path)
    {
        if (OperatingSystem.IsWindows())
            return File.ReadAllText(path + ":Zone.Identifier");

        using var process = Process.Start(
            new ProcessStartInfo("xattr", ["-p", "com.apple.quarantine", path]) { RedirectStandardOutput = true }
        )!;
        string value = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return value;
    }

    [Test]
    public async Task CompletedNativeFileMovesIntoCollisionSafeDestination()
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        string stagingDirectory = Path.Combine(directory, ".staging");
        Directory.CreateDirectory(stagingDirectory);
        string staged = Path.Combine(stagingDirectory, "response");
        await File.WriteAllBytesAsync(staged, [1, 2, 3, 4]);
        Directory.CreateDirectory(Path.Combine(directory, "Morning.mp3"));
        await File.WriteAllBytesAsync(Path.Combine(directory, "Morning (1).mp3"), [9]);

        string saved = await BrowserMediaDownload.ValidateAndPublishAsync(
            staged,
            directory,
            "Morning.mp3",
            null,
            default
        );
        Assert.That(Path.GetFileName(saved), Is.EqualTo("Morning (2).mp3"));
        Assert.That(File.ReadAllBytes(saved), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        Assert.That(File.ReadAllBytes(Path.Combine(directory, "Morning (1).mp3")), Is.EqualTo(new byte[] { 9 }));
        Assert.That(File.Exists(staged), Is.False);
        Assert.That(Directory.GetFiles(directory, "*", SearchOption.AllDirectories), Has.Length.EqualTo(2));
    }

    [TestCase("<html><body>Not media</body></html>")]
    [TestCase("")]
    public async Task InvalidStagedPayloadsAreNotPublished(string payload)
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        string stagingDirectory = Path.Combine(directory, ".staging");
        Directory.CreateDirectory(stagingDirectory);
        string staged = Path.Combine(stagingDirectory, "response");
        File.WriteAllText(staged, payload);
        if (payload.Length == 0)
            await Assert.ThrowsAsync<IOException>(async () =>
                await BrowserMediaDownload.ValidateAndPublishAsync(staged, directory, "Morning.mp3", null, default)
            );
        else
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await BrowserMediaDownload.ValidateAndPublishAsync(staged, directory, "Morning.mp3", "utf-8", default)
            );
        Assert.That(File.Exists(staged), Is.True);
        Assert.That(File.Exists(Path.Combine(directory, "Morning.mp3")), Is.False);
    }

    [TestCase("https://cdn.example.net/8e072?signature=short-lived", "Morning_2.mp3", "audio/mpeg", "Morning_2.mp3")]
    [TestCase(
        "https://files.example/download?filepath=bgm%2Ftrack.mp3&filename=Morning.mp3",
        "Morning.mp3",
        "audio/mpeg",
        "Morning.mp3"
    )]
    [TestCase("https://files.example/download", "Morning.mp3", "application/octet-stream", "Morning.mp3")]
    [TestCase("https://files.example/download", "Morning.mp3", "text/html", null)]
    [TestCase("https://files.example/download", "installer.exe", "application/octet-stream", "installer.exe")]
    [TestCase("https://files.example/download", "Sound pack.zip", "application/zip", "Sound pack.zip")]
    [TestCase("https://files.example/manual.pdf", "manual.pdf", "application/pdf", "manual.pdf")]
    [TestCase("https://files.example/download", "page.html", "text/html", null)]
    [TestCase("https://user:password@files.example/download", "Morning.mp3", "audio/mpeg", null)]
    [TestCase("file:///tmp/Morning.mp3", "Morning.mp3", "audio/mpeg", null)]
    public void NativeResponseFileNamesRequireHttpFilesThatAreNotPages(
        string address,
        string name,
        string mediaType,
        string? expected
    )
    {
        Assert.That(BrowserMediaDownload.GetResponseFileName(new Uri(address), name, mediaType), Is.EqualTo(expected));
    }

    [TestCase("application/pdf", true, null, false)]
    [TestCase("text/plain", true, "inline", false)]
    [TestCase("text/plain", true, "attachments; filename=notes.txt", false)]
    [TestCase("application/pdf", true, "attachment; filename=\"manual.pdf\"", true)]
    [TestCase("text/plain", true, " Attachment ", true)]
    [TestCase("application/zip", false, null, true)]
    [TestCase(null, false, null, true)]
    [TestCase("video/mp4", true, null, true)]
    public void MainFrameResponsesBecomeDownloadsUnlessWebKitShowsThem(
        string? mediaType,
        bool canShow,
        string? disposition,
        bool expected
    )
    {
        Assert.That(BrowserMediaDownload.IsDownloadResponse(mediaType, canShow, disposition), Is.EqualTo(expected));
    }

    [TestCase("clip.MP4", true)]
    [TestCase("photo.jpeg", true)]
    [TestCase("Sound pack.zip", false)]
    [TestCase("clip.mp4.exe", false)]
    [TestCase("Setup", false)]
    public void OnlyFilesWithAMediaExtensionAreMedia(string fileName, bool expected)
    {
        Assert.That(BrowserMediaDownload.IsMediaFile(fileName), Is.EqualTo(expected));
    }

    [TestCase("application/zip", "download")]
    [TestCase("image/png", "download.png")]
    public void FilesWithoutAnyNameAreCalledDownload(string mediaType, string expected)
    {
        Assert.That(
            BrowserMediaDownload.CreateFileName(null, new Uri("https://example.com/"), mediaType),
            Is.EqualTo(expected)
        );
    }

    [TestCase("blob:https://github.com/6c1f9e0e-4d7a-4f1b-9d0e-2f1a3b4c5d6e", true)]
    [TestCase("BLOB:https://github.com/6c1f9e0e", true)]
    [TestCase("data:text/plain;base64,SGVsbG8=", true)]
    [TestCase("https://example.com/data:notes.txt", false)]
    [TestCase("about:blank", false)]
    [TestCase("blob", false)]
    [TestCase(null, false)]
    public void OnlyBlobAndDataAddressesHoldGeneratedFiles(string? address, bool expected)
    {
        Assert.That(BrowserMediaDownload.IsGeneratedFileAddress(address), Is.EqualTo(expected));
    }

    [TestCase("blob:https://github.com/6c1f9e0e-4d7a-4f1b-9d0e-2f1a3b4c5d6e", "https://github.com/")]
    [TestCase("blob:http://localhost:8765/6c1f9e0e", "http://localhost:8765/")]
    [TestCase("blob:null/6c1f9e0e", null)]
    [TestCase("blob:file:///6c1f9e0e", null)]
    [TestCase("data:text/plain;base64,SGVsbG8=", null)]
    [TestCase(null, null)]
    public void OnlyABlobAddressNamesTheOriginThatCreatedTheFile(string? address, string? expected)
    {
        Assert.That(BrowserMediaDownload.GetGeneratedFileOrigin(address)?.AbsoluteUri, Is.EqualTo(expected));
    }

    [TestCase("README.md", "text/plain", "README.md")]
    [TestCase("index.html", "text/html", "index.html")]
    [TestCase("../../notes.txt", "text/plain", "notes.txt")]
    [TestCase("chart", "image/png", "chart.png")]
    [TestCase(null, "image/png", "download.png")]
    [TestCase("", "application/octet-stream", "download")]
    public void GeneratedFilesKeepThePagesNameEvenForAWebPage(string? suggestedName, string mediaType, string expected)
    {
        Assert.That(BrowserMediaDownload.CreateGeneratedFileName(suggestedName, mediaType), Is.EqualTo(expected));
    }

    // GitHub READMEs often start with HTML, and a page may save an empty file. A server's download is refused for
    // either, since a sign-in page could pass for it; a generated file is what its page made.
    [TestCase("<p align=\"center\">\n  <img src=\"logo.png\">\n</p>\n\n# Project\n")]
    [TestCase("")]
    public void GeneratedFilesArePublishedAsThePageMadeThem(string payload)
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        string stagingDirectory = Path.Combine(directory, ".staging");
        Directory.CreateDirectory(stagingDirectory);
        string staged = Path.Combine(stagingDirectory, "response");
        File.WriteAllText(staged, payload);
        Assert.That(
            async () =>
                await BrowserMediaDownload.ValidateAndPublishAsync(staged, directory, "README.md", null, default),
            Throws.Exception
        );

        string saved = BrowserMediaDownload.PublishGeneratedFile(staged, directory, "README.md", default);
        Assert.That(saved, Is.EqualTo(Path.Combine(directory, "README.md")));
        Assert.That(File.ReadAllText(saved), Is.EqualTo(payload));
        Assert.That(File.Exists(staged), Is.False);
    }

    [Test]
    public async Task Downloads_SaveFilesThatAreNotMediaUnderTheirOwnNames()
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        using var client = new HttpClient(new MediaHandler("application/zip", "Sound pack.zip"));
        string file = await new BrowserMediaDownload(client).DownloadAsync(
            new Uri("https://example.com/download?id=7"),
            directory,
            null,
            null,
            default
        );
        Assert.That(Path.GetFileName(file), Is.EqualTo("Sound pack.zip"));
        Assert.That(File.ReadAllBytes(file), Has.Length.EqualTo(200000));
    }

    [Test]
    public async Task Downloads_PreserveExistingFilesAndPublishOnlyCompletedMedia()
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        using var client = new HttpClient(new MediaHandler());
        var downloader = new BrowserMediaDownload(client);
        string first = await downloader.DownloadAsync(
            new Uri("https://example.com/clip.mp4"),
            directory,
            null,
            null,
            default
        );
        string second = await downloader.DownloadAsync(
            new Uri("https://example.com/clip.mp4"),
            directory,
            null,
            null,
            default
        );
        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Not.EqualTo(second));
            Assert.That(File.ReadAllBytes(first), Has.Length.EqualTo(200000));
            Assert.That(File.ReadAllBytes(second), Has.Length.EqualTo(200000));
            Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(2));
        });
    }

    [Test]
    public async Task Downloads_SkipDirectoryAndFileNameCollisions()
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        using var client = new HttpClient(new MediaHandler());
        string existingDirectory = Path.Combine(directory, "clip.mp4");
        Directory.CreateDirectory(existingDirectory);
        string existingFile = Path.Combine(directory, "clip (1).mp4");
        await File.WriteAllTextAsync(existingFile, "existing media");
        string downloaded = await new BrowserMediaDownload(client).DownloadAsync(
            new Uri("https://example.com/clip.mp4"),
            directory,
            null,
            null,
            default
        );
        Assert.That(Path.GetFileName(downloaded), Is.EqualTo("clip (2).mp4"));
        Assert.That(File.ReadAllBytes(downloaded), Has.Length.EqualTo(200000));
        Assert.That(Directory.Exists(existingDirectory), Is.True);
        Assert.That(await File.ReadAllTextAsync(existingFile), Is.EqualTo("existing media"));
        Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(2));
    }

    [Test]
    public async Task Cancellation_RemovesPartialFile()
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        using var client = new HttpClient(new MediaHandler());
        using var cancellation = new CancellationTokenSource();
        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await new BrowserMediaDownload(client).DownloadAsync(
                new Uri("https://example.com/clip.mp4"),
                directory,
                null,
                new CancelProgress(cancellation),
                cancellation.Token
            )
        );
        Assert.That(Directory.GetFiles(directory), Is.Empty);
    }

    [TestCase("https://example.com/sound.opus", "audio/opus", "sound.opus")]
    [TestCase("https://example.com/download", "audio/opus", "download.opus")]
    [TestCase("https://example.com/sound.opus", "audio/ogg", "sound.opus")]
    public async Task OpusDownloadsAcceptTheirContentTypeAndPreserveTheExtension(
        string address,
        string mediaType,
        string expectedName
    )
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        using var client = new HttpClient(new MediaHandler(mediaType));
        var uri = new Uri(address);
        if (uri.AbsolutePath.EndsWith(".opus", StringComparison.Ordinal))
            Assert.That(BrowserMediaDownload.IsMediaLink(uri), Is.True);
        string file = await new BrowserMediaDownload(client).DownloadAsync(uri, directory, null, null, default);
        Assert.That(Path.GetFileName(file), Is.EqualTo(expectedName));
        Assert.That(File.ReadAllBytes(file), Has.Length.EqualTo(200000));
    }

    [TestCase("../../clip.mp4", "video/mp4", "clip.mp4")]
    [TestCase("..\\clip.mp4", "video/mp4", "clip.mp4")]
    [TestCase("program.exe", "video/mp4", "program.mp4")]
    [TestCase("image", "image/png", "image.png")]
    public void FileName_IsConfinedToDestinationAndUsesMediaExtension(string name, string type, string expected)
    {
        Assert.That(
            BrowserMediaDownload.CreateFileName(name, new Uri("https://example.com/download"), type),
            Is.EqualTo(expected)
        );
    }

    [TestCase("CON.mp4", "_CON.mp4")]
    [TestCase("prn.wav", "_prn.mp4")]
    [TestCase("AUX", "_AUX.mp4")]
    [TestCase("CONIN$.mp4", "_CONIN$.mp4")]
    [TestCase("conout$.backup.mp4", "_conout$.backup.mp4")]
    [TestCase("CONOUT$", "_CONOUT$.mp4")]
    [TestCase("nul.backup.mp4", "_nul.backup.mp4")]
    [TestCase("COM1.mp4", "_COM1.mp4")]
    [TestCase("COM9.mp4", "_COM9.mp4")]
    [TestCase("LPT1.mp4", "_LPT1.mp4")]
    [TestCase("LPT9.mp4", "_LPT9.mp4")]
    [TestCase("COM¹.mp4", "_COM¹.mp4")]
    [TestCase("LPT².mp4", "_LPT².mp4")]
    [TestCase("com³.mp4", "_com³.mp4")]
    [TestCase(" CON .mp4. ", "_CON .mp4")]
    [TestCase("CONCERT.mp4", "CONCERT.mp4")]
    [TestCase("COM0.mp4", "COM0.mp4")]
    [TestCase("LPT10.mp4", "LPT10.mp4")]
    [TestCase("report.CON.mp4", "report.CON.mp4")]
    [TestCase("CONINPUT.mp4", "CONINPUT.mp4")]
    public void DownloadNamesAvoidWindowsDevicesWithoutChangingOrdinaryNames(string name, string expected)
    {
        Assert.That(
            BrowserMediaDownload.CreateFileName(name, new Uri("https://example.com/media"), "video/mp4"),
            Is.EqualTo(expected)
        );
    }

    [TestCase("japanese")]
    [TestCase("emoji")]
    [TestCase("combining")]
    [TestCase("ascii")]
    public void DownloadNamesFitTheEncodedComponentLimitWithoutSplittingUnicode(string kind)
    {
        string stem = kind switch
        {
            "japanese" => new string('界', 100),
            "emoji" => "a" + string.Concat(Enumerable.Repeat("😀", 100)),
            "combining" => string.Concat(Enumerable.Repeat("e\u0301", 150)),
            _ => new string('a', 300),
        };
        string name = BrowserMediaDownload.CreateFileName(
            stem + ".mp4",
            new Uri("https://example.com/media"),
            "video/mp4"
        );
        Assert.That(new UTF8Encoding(false, true).GetByteCount(name), Is.LessThanOrEqualTo(240));
        Assert.That(Path.GetExtension(name), Is.EqualTo(".mp4"));
        Assert.That(stem.StartsWith(Path.GetFileNameWithoutExtension(name), StringComparison.Ordinal), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MultibyteNamesAndCollisionSuffixesStayWithinTheComponentLimit(bool useResponseHeader)
    {
        string name = new string('界', 100) + ".mp4";
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        using var client = new HttpClient(new MediaHandler(fileName: useResponseHeader ? name : null));
        var downloader = new BrowserMediaDownload(client);
        var uri = new Uri("https://example.com/" + (useResponseHeader ? "media.mp4" : Uri.EscapeDataString(name)));
        string first = await downloader.DownloadAsync(uri, directory, null, null, default);
        string second = await downloader.DownloadAsync(uri, directory, null, null, default);
        Assert.That(first, Is.Not.EqualTo(second));
        foreach (string file in new[] { first, second })
        {
            Assert.That(Encoding.UTF8.GetByteCount(Path.GetFileName(file)), Is.LessThanOrEqualTo(255));
            Assert.That(Path.GetExtension(file), Is.EqualTo(".mp4"));
            Assert.That(File.ReadAllBytes(file), Has.Length.EqualTo(200000));
        }
    }

    [Test]
    public void TruncationCannotCreateAReservedWindowsName()
    {
        string name = BrowserMediaDownload.CreateFileName(
            "CON" + new string(' ', 500) + "tail.mp4",
            new Uri("https://example.com/media"),
            "video/mp4"
        );
        Assert.That(name, Is.EqualTo("_CON.mp4"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReservedNamesFromUrlsAndResponseHeadersPublishDistinctSafeFiles(bool useResponseHeader)
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        using var client = new HttpClient(new MediaHandler(fileName: useResponseHeader ? "CON.mp4" : null));
        var uri = new Uri(useResponseHeader ? "https://example.com/media.mp4" : "https://example.com/CON.mp4");
        var downloader = new BrowserMediaDownload(client);
        string first = await downloader.DownloadAsync(uri, directory, null, null, default);
        string second = await downloader.DownloadAsync(uri, directory, null, null, default);
        Assert.That(Path.GetFileName(first), Is.EqualTo("_CON.mp4"));
        Assert.That(Path.GetFileName(second), Is.EqualTo("_CON (1).mp4"));
        Assert.That(File.ReadAllBytes(first), Has.Length.EqualTo(200000));
        Assert.That(File.ReadAllBytes(second), Has.Length.EqualTo(200000));
        Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(2));
    }

    [TestCase("text/html")]
    [TestCase("application/xhtml+xml")]
    public void HtmlResponse_IsNotSavedAsMedia(string mediaType)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            BrowserMediaDownload.CreateFileName("clip.mp4", new Uri("https://example.com/clip.mp4"), mediaType)
        );
        Assert.That(error!.Message, Is.EqualTo(Beutl.Language.Strings.WebDownloadHtmlResponse));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("\"\"")]
    public void EmptyDownloadNamesFallBackToTheMediaUrl(string suggestedName)
    {
        Assert.That(
            BrowserMediaDownload.CreateFileName(
                suggestedName,
                new Uri("https://example.com/clip.mp4?download=1"),
                "application/octet-stream"
            ),
            Is.EqualTo("clip.mp4")
        );
    }

    [Test]
    public async Task EmptyContentDispositionUsesTheDownloadAttributeName()
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        using var client = new HttpClient(new MediaHandler("application/octet-stream", "\"\""));
        string file = await new BrowserMediaDownload(client).DownloadAsync(
            new Uri("https://example.com/download"),
            directory,
            "clip.mp4",
            null,
            default
        );
        Assert.That(Path.GetFileName(file), Is.EqualTo("clip.mp4"));
        Assert.That(File.ReadAllBytes(file), Has.Length.EqualTo(200000));
    }

    [Test]
    public async Task ProjectDestinationAndImport_UseOwningProjectAndCurrentPlayhead()
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        var project = new Project { Uri = new Uri(Path.Combine(directory, "project.bep")) };
        var scene = new Scene { Uri = new Uri(Path.Combine(directory, "scene.scene")) };
        project.Items.Add(scene);
        var adder = new Mock<IElementAdder>();
        adder
            .Setup(x => x.AddAsync(It.IsAny<IReadOnlyList<ElementDescription>>(), It.IsAny<CancellationToken>()))
            .Returns(
                (IReadOnlyList<ElementDescription> descriptions, CancellationToken _) =>
                    ValueTask.FromResult(
                        ElementAddResult.Succeeded([new ElementAddItemResult(descriptions[0], new Element(), [])])
                    )
            );
        var clock = new Mock<IEditorClock>();
        using var time = new ReactivePropertySlim<MediaTime>(MediaTime.FromSeconds(12));
        clock.SetupGet(x => x.CurrentTime).Returns(time);
        var context = Beutl.UnitTests.TestInfrastructure.TestEditorContext.CreateMock();
        context.SetupGet(x => x.Object).Returns(scene);
        context.Setup(x => x.GetService(typeof(IElementAdder))).Returns(adder.Object);
        context.Setup(x => x.GetService(typeof(IEditorClock))).Returns(clock.Object);
        using var vm = new WebBrowserTabViewModel(context.Object);
        Assert.That(vm.ProjectDownloadDirectory, Is.EqualTo(Path.Combine(directory, "resources", "downloads")));
        using var cancellation = new CancellationTokenSource();
        await vm.AddDownloadedMediaAsync("clip.mp4", cancellation.Token);
        adder.Verify(
            x =>
                x.AddAsync(
                    It.Is<IReadOnlyList<ElementDescription>>(items =>
                        items.Count == 1
                        && ((ElementSource.File)items[0].Source).FileName == "clip.mp4"
                        && items[0].Start == MediaTime.FromSeconds(12)
                        && items[0].Layer == 0
                        && items[0].Length == MediaTime.FromSeconds(5)
                    ),
                    cancellation.Token
                ),
            Times.Once
        );
    }

    [Test]
    public async Task Import_AwaitsThePipelineAndReportsReturnedFailures()
    {
        var completion = new TaskCompletionSource<ElementAddResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adder = new Mock<IElementAdder>();
        adder
            .Setup(x => x.AddAsync(It.IsAny<IReadOnlyList<ElementDescription>>(), It.IsAny<CancellationToken>()))
            .Returns(() => new ValueTask<ElementAddResult>(completion.Task));
        var context = Beutl.UnitTests.TestInfrastructure.TestEditorContext.CreateMock();
        context
            .SetupGet(x => x.Object)
            .Returns(new Scene { Uri = new Uri(Path.Combine(Path.GetTempPath(), "browser-import.scene")) });
        context.Setup(x => x.GetService(typeof(IElementAdder))).Returns(adder.Object);
        using var vm = new WebBrowserTabViewModel(context.Object);

        Task pending = vm.AddDownloadedMediaAsync("clip.mp4", CancellationToken.None);
        Assert.That(pending.IsCompleted, Is.False);
        completion.SetResult(ElementAddResult.Failed(new ElementSourcePreflightFailure("Decoder unavailable")));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await pending);
        Assert.That(error!.Message, Is.EqualTo("Decoder unavailable"));
    }

    [Test]
    public async Task ANativeTransferIsSavedOnceAndItsStagingFolderGoes()
    {
        using var temporary = new TemporaryDirectory();
        bool saving = false,
            released = false;
        string? staged = null;

        Task<string> Save() =>
            BrowserMediaDownload.SaveStagedAsync(
                ref saving,
                temporary.Path,
                path =>
                {
                    staged = path;
                    File.WriteAllText(path, "body");
                    return Task.FromResult("published");
                },
                cancel: () => { },
                release: () => released = true,
                CancellationToken.None
            );

        Assert.That(await Save(), Is.EqualTo("published"));
        Assert.Multiple(() =>
        {
            Assert.That(released, Is.True);
            Assert.That(Directory.Exists(Path.GetDirectoryName(staged)), Is.False);
        });
        Assert.Throws<InvalidOperationException>(() => Save());
    }

    // Stands for an engine that still holds its file: a folder that cannot be listed for deletion, or an open file on
    // Windows.
    [Test]
    public async Task AStagingFolderThatCannotBeRemovedDoesNotHideTheSavedFile()
    {
        using var temporary = new TemporaryDirectory();
        bool saving = false;
        string? held = null;
        FileStream? open = null;
        try
        {
            string published = await BrowserMediaDownload.SaveStagedAsync(
                ref saving,
                temporary.Path,
                path =>
                {
                    held = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "held")).FullName;
                    open = new FileStream(
                        Path.Combine(held, "file"),
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None
                    );
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    return Task.FromResult("published");
                },
                cancel: () => { },
                release: () => { },
                CancellationToken.None
            );

            Assert.That(published, Is.EqualTo("published"));
            Assert.That(Directory.Exists(held), Is.True);
        }
        finally
        {
            open?.Dispose();
            if (held is not null && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private sealed class PartialContentHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Assert.That(request.Headers.Range, Is.Null);
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
            content.Headers.ContentRange = new ContentRangeHeaderValue(0, 2, 1000);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.PartialContent) { RequestMessage = request, Content = content }
            );
        }
    }

    private sealed class MediaHandler(string mediaType = "video/mp4", string? fileName = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var content = new ByteArrayContent(new byte[200000]);
            content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            if (fileName != null)
                content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                {
                    FileName = fileName,
                };
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request }
            );
        }
    }
}
