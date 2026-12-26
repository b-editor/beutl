using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Moq;
using static Beutl.HeadlessUITests.CommandPaletteTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class CommandPaletteReviewTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Switching_editors_cancels_delayed_prompts_before_or_between_steps(bool betweenSteps)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool waiting = false;
        string? result = "pending";
        var (palette, editor) = CreatePalette(async execution =>
        {
            if (betweenSteps)
                await execution.Interaction!.ShowInputAsync(new ContextCommandInputOptions());
            waiting = true;
            await gate.Task;
            result = await execution.Interaction!.ShowInputAsync(new ContextCommandInputOptions());
        });
        using (palette)
        {
            palette.Open();
            Task operation = palette.ExecuteSelectedAsync();
            if (betweenSteps)
                await palette.ExecuteSelectedAsync();
            await UntilAsync(() => waiting);
            var context = TestShell.CreateEditorContextMock();
            context
                .Setup(x => x.GetService(typeof(Beutl.Configuration.GlobalConfiguration)))
                .Returns(TestShell.Configuration);
            context.Setup(x => x.GetService(typeof(Beutl.Media.FontManager))).Returns(TestShell.FontManager);
            context.Setup(x => x.GetService(typeof(Beutl.Media.Decoding.DecoderRegistry))).Returns(TestShell.Decoders);
            context
                .Setup(x => x.GetService(typeof(Beutl.Services.INotificationService)))
                .Returns(TestShell.Notifications);
            context.SetupGet(item => item.Object).Returns(new Scene());
            context.SetupGet(item => item.Extension).Returns(SceneEditorExtension.Instance);
            editor.SelectedTabItem.Value = new EditorTabItem(context.Object);
            HeadlessTestHelpers.Settle();
            gate.SetResult();
            await UntilAsync(() => operation.IsCompleted || palette.Prompt.Value is { IsCompleted: false });
            bool reopened = palette.IsOpen.Value;
            palette.Close();
            await operation;
            Assert.Multiple(() =>
            {
                Assert.That(reopened, Is.False);
                Assert.That(result, Is.Null);
            });
        }
    }

    [AvaloniaTest]
    [TestCase("query")]
    [TestCase("submit")]
    [TestCase("initial")]
    public async Task Validator_failures_abort_the_interaction_and_report_an_error(string phase)
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);
        bool fail = phase == "initial";
        string? result = "pending";
        var (palette, _) = CreatePalette(async execution =>
            result = await execution.Interaction!.ShowInputAsync(
                new ContextCommandInputOptions
                {
                    Validate = _ => fail ? throw new InvalidOperationException("Validator failed.") : null,
                }
            )
        );
        using (palette)
        {
            try
            {
                palette.Open();
                Task operation = palette.ExecuteSelectedAsync();
                fail = true;
                Exception? failure = null;
                try
                {
                    if (phase == "submit")
                        await palette.ExecuteSelectedAsync();
                    else if (phase == "query")
                        palette.Query.Value = "edited value";
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                bool closed = !palette.IsOpen.Value && palette.Prompt.Value is null;
                palette.Close();
                await operation;
                Assert.Multiple(() =>
                {
                    Assert.That(failure, Is.Null);
                    Assert.That(closed, Is.True);
                    Assert.That(result, Is.Null);
                    Assert.That(notifications.All, Has.Count.EqualTo(1));
                });
            }
            finally
            {
                palette.Close();
            }
        }
    }

    [AvaloniaTest]
    public async Task Cancellation_callback_failures_cannot_skip_prompt_cleanup()
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);
        string? result = "pending";
        var (palette, _) = CreatePalette(async execution =>
        {
            using var registration = execution.CancellationToken.Register(() =>
                throw new InvalidOperationException("Cancellation callback failed.")
            );
            result = await execution.Interaction!.ShowInputAsync(new ContextCommandInputOptions());
        });
        using (palette)
        {
            try
            {
                palette.Open();
                Task operation = palette.ExecuteSelectedAsync();
                Exception? failure = null;
                try
                {
                    palette.Close();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                bool closed = !palette.IsOpen.Value && palette.Prompt.Value is null;
                palette.Close();
                await operation;
                Assert.Multiple(() =>
                {
                    Assert.That(failure, Is.Null);
                    Assert.That(closed, Is.True);
                    Assert.That(result, Is.Null);
                    Assert.That(notifications.All, Has.Count.EqualTo(1));
                });
            }
            finally
            {
                palette.Close();
            }
        }
    }

    [AvaloniaTest]
    public async Task Retired_non_notifier_extension_can_unload_while_its_snapshot_is_retained()
    {
        var (service, snapshot, assembly) = CreateRetiredCollectibleSnapshot();
        for (int i = 0; i < 20 && assembly.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10);
        }
        Assert.That(assembly.IsAlive, Is.False);
        Assert.That(snapshot.Single().CanExecute(), Is.False);
        GC.KeepAlive(snapshot);
        GC.KeepAlive(service);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (
        CommandPaletteService Service,
        IReadOnlyList<PaletteCommand> Snapshot,
        WeakReference Assembly
    ) CreateRetiredCollectibleSnapshot()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("PaletteCollectible" + Guid.NewGuid().ToString("N")),
            AssemblyBuilderAccess.RunAndCollect
        );
        Type type = assembly
            .DefineDynamicModule("Palette")
            .DefineType("CollectibleCommand", TypeAttributes.Public, typeof(CollectibleCommandExtensionBase))
            .CreateType()!;
        var extension = (ViewExtension)Activator.CreateInstance(type)!;
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(-43004, [extension]);
        var manager = new ContextCommandManager(new ContextCommandSettingsStore(), new NotificationService());
        manager.Register(extension);
        var service = new CommandPaletteService(
            manager,
            new FixedHandlerProvider(new Handler(_ => Task.CompletedTask)),
            () => null,
            new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            provider
        );
        IReadOnlyList<PaletteCommand> snapshot = service.EnumerateCommands();
        manager.Unregister(extension);
        provider.RemoveExtensions(-43004).DrainAsync().AsTask().GetAwaiter().GetResult();
        return (service, snapshot, new WeakReference(type.Assembly));
    }

    public class CollectibleCommandExtensionBase : ViewExtension
    {
        public override IEnumerable<ContextCommandDefinition> ContextCommands =>
            [
                new("test.collectible", "Collectible command")
                {
                    Scope = ContextCommandScope.Extension,
                    ExecuteAsync = static _ => Task.CompletedTask,
                },
            ];
    }
}
