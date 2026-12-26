using Avalonia.Headless.NUnit;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;

namespace Beutl.HeadlessUITests;

public class OutputFileSafetyTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Cancellation_preserves_existing_output_and_removes_only_staging(bool writePartialFile)
    {
        EditViewModel editor = await OpenEditorAsync();
        string destination = CreateExistingOutput(editor);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var encoder = new TestEncoder(
            encode: async (controller, token) =>
            {
                if (writePartialFile)
                    File.WriteAllText(controller.OutputFile, "partial");
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        );
        using var output = CreateOutput(editor, destination, encoder);
        using var cancellation = new CancellationTokenSource();
        Task<Exception?> execution = CaptureFailure(output.RunAsync(cancellation.Token));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(File.ReadAllText(destination), Is.EqualTo("previous complete output"));
            cancellation.Cancel();
            Assert.That(await execution, Is.InstanceOf<OperationCanceledException>());
            Assert.That(output.ProgressText.Value, Is.EqualTo(MessageStrings.Canceled));
            Assert.That(File.ReadAllText(destination), Is.EqualTo("previous complete output"));
            AssertNoStaging(destination);
        }
        finally
        {
            cancellation.Cancel();
            await execution;
        }
    }

    [AvaloniaTest]
    public async Task Encoder_failure_preserves_the_existing_output()
    {
        EditViewModel editor = await OpenEditorAsync();
        string destination = CreateExistingOutput(editor);
        var encoder = new TestEncoder(
            encode: (controller, _) =>
            {
                File.WriteAllText(controller.OutputFile, "partial");
                throw new IOException("encoder failed after writing");
            }
        );
        using var output = CreateOutput(editor, destination, encoder);

        Assert.That(await CaptureFailure(output.RunAsync(CancellationToken.None)), Is.TypeOf<IOException>());
        Assert.That(File.ReadAllText(destination), Is.EqualTo("previous complete output"));
        Assert.That(output.ProgressText.Value, Is.EqualTo("encoder failed after writing"));
        AssertNoStaging(destination);
    }

    [AvaloniaTest]
    public async Task Success_publishes_the_complete_output_and_preserves_encoder_settings()
    {
        EditViewModel editor = await OpenEditorAsync();
        string destination = CreateExistingOutput(editor);
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(destination, mode);
        TestController? executionController = null;
        var encoder = new TestEncoder(
            encode: (controller, _) =>
            {
                executionController = controller;
                Assert.That(File.ReadAllText(destination), Is.EqualTo("previous complete output"));
                File.WriteAllText(controller.OutputFile, "new");
                return Task.CompletedTask;
            }
        );
        using var output = CreateOutput(editor, destination, encoder);
        EncodingController settings = output.Controller.Value!;
        settings.VideoSettings.FrameRate.Value = new Rational(24, 1);
        settings.VideoSettings.DestinationSize.Value = new PixelSize(128, 72);
        settings.AudioSettings.SampleRate.Value = 48000;

        await output.RunAsync(CancellationToken.None);

        if (!OperatingSystem.IsWindows())
            Assert.That(File.GetUnixFileMode(destination), Is.EqualTo(mode));
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(destination), Is.EqualTo("new"));
            Assert.That(output.ProgressText.Value, Is.EqualTo(Strings.Completed));
            Assert.That(output.Controller.Value, Is.SameAs(settings));
            Assert.That(executionController!.OutputFile, Is.Not.EqualTo(destination));
            Assert.That(Path.GetFileName(executionController.OutputFile), Is.EqualTo(Path.GetFileName(destination)));
            Assert.That(executionController.VideoSettings.FrameRate.Value, Is.EqualTo(new Rational(24, 1)));
            Assert.That(executionController.VideoSettings.DestinationSize.Value, Is.EqualTo(new PixelSize(128, 72)));
            Assert.That(executionController.AudioSettings.SampleRate.Value, Is.EqualTo(48000));
        });
        AssertNoStaging(destination);
    }

    [AvaloniaTest]
    public async Task Cancellation_after_encoding_but_before_publication_preserves_the_previous_output()
    {
        EditViewModel editor = await OpenEditorAsync();
        string destination = CreateExistingOutput(editor);
        using var cancellation = new CancellationTokenSource();
        var encoder = new TestEncoder(
            encode: (controller, _) =>
            {
                File.WriteAllText(controller.OutputFile, "completed but cancelled");
                cancellation.Cancel();
                return Task.CompletedTask;
            }
        );
        using var output = CreateOutput(editor, destination, encoder);

        Assert.That(
            await CaptureFailure(output.RunAsync(cancellation.Token)),
            Is.InstanceOf<OperationCanceledException>()
        );
        Assert.That(File.ReadAllText(destination), Is.EqualTo("previous complete output"));
        AssertNoStaging(destination);
    }

    [AvaloniaTest]
    public async Task Publication_failure_is_not_reported_as_success_and_keeps_the_output()
    {
        EditViewModel editor = await OpenEditorAsync();
        string destination = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "directory.mp4");
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "keep.txt"), "keep");
        var encoder = new TestEncoder(
            encode: (controller, _) =>
            {
                File.WriteAllText(controller.OutputFile, "new");
                return Task.CompletedTask;
            }
        );
        using var output = CreateOutput(editor, destination, encoder);

        Assert.That(await CaptureFailure(output.RunAsync(CancellationToken.None)), Is.Not.Null);
        Assert.That(output.ProgressText.Value, Is.Not.EqualTo(MessageStrings.Canceled));
        Assert.That(File.ReadAllText(Path.Combine(destination, "keep.txt")), Is.EqualTo("keep"));
        // The finished encode stays where the error says.
        string kept = Directory.GetDirectories(Path.GetDirectoryName(destination)!, ".beutl-output-*").Single();
        Assert.That(File.ReadAllText(Path.Combine(kept, "directory.mp4")), Is.EqualTo("new"));
        Assert.That(output.ProgressText.Value, Does.Contain(kept));
    }

    private static async Task<EditViewModel> OpenEditorAsync()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        string directory = Path.Combine(
            BeutlHomeIsolation.CurrentHome!,
            "output-safety-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        var scene = new Scene
        {
            Uri = new Uri(Path.Combine(directory, "main.scene")),
            FrameSize = { Value = new PixelSize(64, 64) },
            Duration = { Value = MediaTime.FromSeconds(0.1) },
        };
        CoreSerializer.StoreToUri(scene, scene.Uri);
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        return (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
    }

    private static string CreateExistingOutput(EditViewModel editor)
    {
        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "existing movie.mp4");
        File.WriteAllText(path, "previous complete output");
        return path;
    }

    private static OutputViewModel CreateOutput(EditViewModel editor, string destination, TestEncoder encoder)
    {
        var output = new OutputViewModel(editor);
        output.DestinationFile.Value = destination;
        output.SelectedEncoder.Value = encoder;
        HeadlessTestHelpers.Settle();
        return output;
    }

    private static void AssertNoStaging(string destination) =>
        Assert.That(Directory.GetDirectories(Path.GetDirectoryName(destination)!, ".beutl-output-*"), Is.Empty);

    private static async Task<Exception?> CaptureFailure(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
