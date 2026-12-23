using System.Buffers.Binary;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Editor.Services.AI;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AiResultImporterTests
{
    [AvaloniaTest]
    public async Task ImportImage_StagesProjectResource()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("ai-result-importer");
        using var bitmap = new Bitmap(2, 2);
        var importer = new AiResultImporter(
            editor.Scene,
            editor.GetRequiredService<IElementAdder>(), new Beutl.Media.Decoding.DecoderRegistry(new()));

        ElementAddResult result = await importer.ImportImageAsync(
            bitmap,
            new AiResultImportOptions(
                MediaTime.Zero,
                MediaTime.FromSeconds(5),
                0,
                "AI image"));
        HeadlessTestHelpers.Settle();

        IReadOnlyList<Element> elements = result.Elements;
        string resourcePath = elements.Single().Objects
            .OfType<Beutl.Graphics.SourceImage>()
            .Single()
            .Source.Value!.Uri.LocalPath;
        Assert.Multiple(() =>
        {
            Assert.That(resourcePath, Does.Contain(Path.Combine("resources", "ai")));
            Assert.That(File.Exists(resourcePath), Is.True);
            Assert.That(elements[0].Name.Value, Is.EqualTo("AI image"));
            Assert.That(Directory.EnumerateFiles(Path.GetDirectoryName(resourcePath)!, "*.tmp"), Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task ImportImage_EncodeFailureDoesNotPublishResourceOrElement()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("ai-result-importer-encode-failure");
        using var bitmap = new Bitmap(new SKBitmap());
        var adder = new CapturingElementAdder(producedElementCount: 1);
        var importer = new AiResultImporter(editor.Scene, adder, new Beutl.Media.Decoding.DecoderRegistry(new()));
        string resourceDirectory = Path.Combine(
            Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!,
            "resources",
            "ai");

        await Assert.ThrowsAsync<IOException>(() => importer.ImportImageAsync(
            bitmap,
            new AiResultImportOptions(
                MediaTime.Zero,
                MediaTime.FromSeconds(5),
                0,
                "AI image")));

        Assert.Multiple(() =>
        {
            Assert.That(adder.StagedPath, Is.Null);
            Assert.That(Directory.EnumerateFiles(resourceDirectory), Is.Empty);
        });
    }

    [Test]
    public void OutpaintDimensions_RejectExpandedPixelBoundsBeforeMakeBorder()
    {
        Assert.That(
            AiRequestRules.GetOutpaintDimensions(1_365, 1_365, 100),
            Is.EqualTo((4_095, 4_095, 1_365, 1_365)));
        Assert.Throws<InvalidDataException>(() =>
            AiRequestRules.GetOutpaintDimensions(1_366, 1_366, 100));
    }

    [AvaloniaTest]
    public async Task ImportVideo_StagesAndImportsEveryProducedElement()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("ai-video-importer");
        var adder = new CapturingElementAdder(producedElementCount: 2);
        var importer = new AiResultImporter(editor.Scene, adder, new Beutl.Media.Decoding.DecoderRegistry(new()), AcceptVideoAsync);

        ElementAddResult result = await ImportVideoFileAsync(
            importer,
            new byte[] { 1, 2, 3, 4 },
            new AiResultImportOptions(
                MediaTime.Zero,
                MediaTime.FromSeconds(4),
                0,
                "AI video"));

        Assert.Multiple(() =>
        {
            Assert.That(adder.StagedPath, Does.EndWith(".mp4"));
            Assert.That(File.ReadAllBytes(adder.StagedPath!), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            Assert.That(result.Elements, Has.Count.EqualTo(2));
        });
    }

    [AvaloniaTest]
    public async Task ImportVideoPath_PreservesWebmExtension()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("ai-webm-importer");
        var adder = new CapturingElementAdder(producedElementCount: 1);
        var importer = new AiResultImporter(editor.Scene, adder, new Beutl.Media.Decoding.DecoderRegistry(new()), AcceptVideoAsync);
        string sourcePath = Path.Combine(Path.GetTempPath(), $"source-{Guid.NewGuid():N}.webm");
        await File.WriteAllBytesAsync(sourcePath, [1, 2, 3]);
        try
        {
            await importer.ImportVideoAsync(
                sourcePath,
                new AiResultImportOptions(
                    MediaTime.Zero,
                    MediaTime.FromSeconds(4),
                    0,
                    "AI video"));

            Assert.That(adder.StagedPath, Does.EndWith(".webm"));
        }
        finally
        {
            File.Delete(sourcePath);
        }
    }

    [AvaloniaTest]
    public async Task RejectedVideoBatch_RemovesStagedProjectResource()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("ai-rejected-importer");
        var adder = new CapturingElementAdder(producedElementCount: 0);
        var importer = new AiResultImporter(editor.Scene, adder, new Beutl.Media.Decoding.DecoderRegistry(new()), AcceptVideoAsync);

        ElementAddResult result = await ImportVideoFileAsync(
            importer,
            new byte[] { 1, 2, 3, 4 },
            new AiResultImportOptions(
                MediaTime.Zero,
                MediaTime.FromSeconds(4),
                0,
                "AI video"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure, Is.TypeOf<ElementMaterializationFailure>());
            Assert.That(result.Elements, Is.Empty);
            Assert.That(adder.StagedPath, Is.Not.Null);
            Assert.That(File.Exists(adder.StagedPath), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task ImportVideo_InvalidContainerIsRejectedBeforeElementMaterialization()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            $"beutl-invalid-ai-video-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var scene = new Scene(640, 480, "invalid-video")
        {
            Uri = new Uri(Path.Combine(directory, "scene.scene")),
        };
        var adder = new CapturingElementAdder(producedElementCount: 1);
        var importer = new AiResultImporter(scene, adder, new Beutl.Media.Decoding.DecoderRegistry(new()));
        string resourceDirectory = Path.Combine(directory, "resources", "ai");
        try
        {
            try
            {
                await ImportVideoFileAsync(
                    importer,
                    new byte[] { 1, 2, 3, 4 },
                    new AiResultImportOptions(
                        MediaTime.Zero,
                        MediaTime.FromSeconds(4),
                        0,
                        "AI video"));
                Assert.Fail("A truncated AI video must be rejected before materialization.");
            }
            catch (InvalidDataException)
            {
            }

            Assert.Multiple(() =>
            {
                Assert.That(adder.StagedPath, Is.Null);
                Assert.That(
                    Directory.Exists(resourceDirectory)
                        ? Directory.EnumerateFiles(resourceDirectory)
                        : [],
                    Is.Empty);
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase(".mp4")]
    [TestCase(".mov")]
    public void VideoContainerSignature_AcceptsLegalBoxesBeforeFileType(string extension)
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            $"beutl-leading-boxes-{Guid.NewGuid():N}{extension}");
        var bytes = new byte[56];
        WriteBoxHeader(bytes.AsSpan(0, 8), 8, "free"u8);
        WriteBoxHeader(bytes.AsSpan(8, 32), 1, "uuid"u8);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(16, 8), 32);
        WriteBoxHeader(bytes.AsSpan(40, 16), 16, "ftyp"u8);
        "isom"u8.CopyTo(bytes.AsSpan(48, 4));
        try
        {
            File.WriteAllBytes(path, bytes);

            Assert.DoesNotThrow(() => AiResultImporter.ValidateVideoContainerSignature(path));
        }
        finally
        {
            File.Delete(path);
        }

        static void WriteBoxHeader(
            Span<byte> destination,
            uint size,
            ReadOnlySpan<byte> type)
        {
            BinaryPrimitives.WriteUInt32BigEndian(destination[..4], size);
            type.CopyTo(destination[4..8]);
        }
    }

    [Test]
    public void VideoContainerSignature_RejectsMalformedNormalAndExtendedBoxes()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            $"beutl-malformed-box-{Guid.NewGuid():N}.mp4");
        (string Name, byte[] Bytes)[] cases =
        [
            ("truncated normal header", new byte[7]),
            ("undersized normal box", BoxHeader(7)),
            ("oversized normal box", BoxHeader(9)),
            ("truncated extended header", BoxHeader(1)),
            ("undersized extended box", ExtendedBoxHeader(15)),
            ("oversized extended box", ExtendedBoxHeader(17)),
        ];
        try
        {
            foreach ((string name, byte[] bytes) in cases)
            {
                File.WriteAllBytes(path, bytes);
                Assert.Throws<InvalidDataException>(
                    () => AiResultImporter.ValidateVideoContainerSignature(path),
                    name);
            }
        }
        finally
        {
            File.Delete(path);
        }

        static byte[] BoxHeader(uint size)
        {
            var result = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), size);
            "free"u8.CopyTo(result.AsSpan(4, 4));
            return result;
        }

        static byte[] ExtendedBoxHeader(ulong size)
        {
            var result = BoxHeader(1);
            Array.Resize(ref result, 16);
            BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(8, 8), size);
            return result;
        }
    }

    private static Task AcceptVideoAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.That(File.Exists(path), Is.True);
        return Task.CompletedTask;
    }

    private static async Task<ElementAddResult> ImportVideoFileAsync(
        AiResultImporter importer,
        byte[] bytes,
        AiResultImportOptions options)
    {
        string sourcePath = Path.Combine(Path.GetTempPath(), $"source-{Guid.NewGuid():N}.mp4");
        await File.WriteAllBytesAsync(sourcePath, bytes);
        try
        {
            return await importer.ImportVideoAsync(sourcePath, options);
        }
        finally
        {
            File.Delete(sourcePath);
        }
    }

    private sealed class CapturingElementAdder(int producedElementCount) : IElementAdder
    {
        public string? StagedPath { get; private set; }

        public ValueTask<ElementAddResult> AddAsync(
            IReadOnlyList<ElementDescription> descriptions,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ElementDescription description = descriptions.Single();
            StagedPath = ((ElementSource.File)description.Source).FileName;
            var result = new List<Element>(producedElementCount);
            for (int index = 0; index < producedElementCount; index++)
            {
                result.Add(new Element());
            }
            ElementAddResult addResult = result.Count == 0
                ? ElementAddResult.Failed(
                    new ElementMaterializationFailure("The test element could not be materialized."))
                : ElementAddResult.Succeeded(
                [
                    new ElementAddItemResult(
                        description,
                        result[0],
                        result.Skip(1).ToArray()),
                ]);
            return ValueTask.FromResult(addResult);
        }
    }
}
