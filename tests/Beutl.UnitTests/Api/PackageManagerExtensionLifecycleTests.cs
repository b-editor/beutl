using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.CompilerServices;
using Beutl.Api.Services;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.UnitTests.Api;

[TestFixture]
[NonParallelizable]
public class PackageManagerExtensionLifecycleTests
{
    [SetUp]
    public void SetUp()
    {
        SuccessfulViewExtension.Reset();
        FailingViewExtension.Reset();
        FaultedDrainMcpToolExtension.Reset();
        LeaseManagedMcpToolExtension.Reset();
        MaterializingElementSourceHandlerExtension.Reset();
    }

    [Test]
    public async Task Load_and_Unload_receive_the_same_host_context()
    {
        using var library = new Beutl.Services.LibraryService();
        string directory = Path.Combine(Path.GetTempPath(), $"extension-templates-{Guid.NewGuid():N}");
        using var templates = new ObjectTemplateService(TestFonts.RenderServices, directory);
        using var services = new EditorServiceRegistry()
            .AddOwned<Beutl.Services.INotificationService>(() => new Beutl.Services.NotificationService())
            .Add<Beutl.Media.FontManager>(() => TestFonts.Manager)
            .AddOwned(() => new Beutl.Media.Decoding.DecoderRegistry(new()))
            .Add(() => library)
            .Add(() => templates);
        PackageManager manager = CreatePackageManager(out _, out var provider, services);
        try
        {
            var package = new LocalPackage { Name = "Registering" };
            manager.LoadExtensionsAndRegister(null, package, [], null, [typeof(RegisteringExtension)]);
            var extension = provider.GetExtensions<RegisteringExtension>().Single();
            Assert.That(await manager.Unload(package), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(extension.LoadContext?.Services, Is.SameAs(services));
                Assert.That(extension.UnloadContext, Is.SameAs(extension.LoadContext));
                Assert.That(extension.Templates, Is.SameAs(templates));
                Assert.That(library.FindItem(typeof(RegisteringExtension)), Is.Not.Null);
            });
        }
        finally
        {
            templates.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void Loading_the_same_library_extension_in_two_hosts_preserves_each_editors_template_choices()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        try
        {
            string firstDirectory = directory.CreateSubdirectory("first").FullName;
            var template = ObjectTemplateItem.CreateFromInstance(new Element(), "Clip");
            File.WriteAllText(
                Path.Combine(firstDirectory, "Clip.json"),
                ObjectTemplateItem.ToJson(template).ToJsonString()
            );
            using var firstTemplates = new ObjectTemplateService(TestFonts.RenderServices, firstDirectory);
            using var secondTemplates = new ObjectTemplateService(
                TestFonts.RenderServices,
                directory.CreateSubdirectory("second").FullName
            );
            var firstEditor = CreateEditor(firstTemplates);
            var secondEditor = CreateEditor(secondTemplates);
            PackageManager first = CreatePackageManager(out _, out _, firstEditor);
            PackageManager second = CreatePackageManager(out _, out _, secondEditor);

            first.LoadExtension(LibraryTabExtension.Instance);
            Assert.That(CanAddTemplate(first, firstEditor), Is.True);
            second.LoadExtension(LibraryTabExtension.Instance);
            Assert.That(CanAddTemplate(second, secondEditor), Is.False);
            Assert.That(CanAddTemplate(first, firstEditor), Is.True);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static TestEditorContext CreateEditor(ObjectTemplateService templates)
        {
            var scene = new Scene();
            var editor = new TestEditorContext(scene);
            editor.AddService(scene);
            editor.AddService(templates);
            return editor;
        }

        static bool CanAddTemplate(PackageManager loader, IEditorContext editor)
        {
            var command = loader
                .ContextCommandManager.GetDefinitions<LibraryTabExtension>()
                .Single(entry => entry.Definition.Id == "library.addElementFromTemplate")
                .Definition;
            return command.CanRun(null, new ContextCommandExecution(command.Id) { EditorContext = editor });
        }
    }

    [Export]
    private sealed class RegisteringExtension : Extension
    {
        public IExtensionContext? LoadContext { get; private set; }
        public IExtensionContext? UnloadContext { get; private set; }
        public ObjectTemplateService? Templates { get; private set; }

        public override void Load(IExtensionContext context)
        {
            LoadContext = context;
            context
                .Services.GetRequiredService<Beutl.Services.LibraryService>()
                .Register<RegisteringExtension>("test.extension", "Test extension");
            Templates = context.Services.GetRequiredService<ObjectTemplateService>();
        }

        public override void Unload(IExtensionContext context) => UnloadContext = context;
    }

    [Export]
    private sealed class AskingExtension : Extension
    {
        public LocalPackage? PackageAtLoad { get; private set; }

        public override void Load(IExtensionContext context) => PackageAtLoad = ExtensionGuard.GetPackage(this);
    }

    // What it registers while it loads is known by the package from then on.
    [Test]
    public void The_package_of_an_extension_is_known_while_it_loads()
    {
        PackageManager manager = CreatePackageManager(out _, out _);
        var package = new LocalPackage { Name = "Test.Package" };

        Extension extension = manager.LoadPackageExtensions([typeof(AskingExtension)], package).Single();

        Assert.That(((AskingExtension)extension).PackageAtLoad, Is.SameAs(package));
    }

    [Export]
    private sealed class SoftwareExtension : RuntimeComponentExtension
    {
        public override RuntimeComponent GetComponent() => throw new NotSupportedException();

        public override void Load(IExtensionContext context) { }
    }

    // An extension that looks for the software as it loads finds it, whatever the order of the types is.
    [Test]
    public void The_software_of_a_package_is_loaded_before_its_other_extensions()
    {
        PackageManager manager = CreatePackageManager(out _, out _);

        List<Extension> extensions = manager.LoadPackageExtensions([
            typeof(AskingExtension),
            typeof(SoftwareExtension),
        ]);

        Assert.That(
            extensions.Select(extension => extension.GetType()),
            Is.EqualTo(new[] { typeof(SoftwareExtension), typeof(AskingExtension) })
        );
    }

    [Test]
    public void LoadPackageExtensions_RollsBackLoadedExtensions_WhenLaterExtensionFails()
    {
        PackageManager manager = CreatePackageManager(out ContextCommandManager commandManager, out _);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            manager.LoadPackageExtensions([typeof(SuccessfulViewExtension), typeof(FailingViewExtension)])
        );

        Assert.That(exception!.Message, Is.EqualTo("boom"));
        Assert.That(commandManager.GetDefinitions(typeof(SuccessfulViewExtension)), Is.Empty);
        Assert.That(commandManager.GetDefinitions(typeof(FailingViewExtension)), Is.Empty);
        Assert.That(SuccessfulViewExtension.LoadCount, Is.EqualTo(1));
        Assert.That(SuccessfulViewExtension.UnloadCount, Is.EqualTo(1));
        Assert.That(FailingViewExtension.LoadCount, Is.EqualTo(1));
        Assert.That(FailingViewExtension.UnloadCount, Is.EqualTo(1));
    }

    [TestCase("new PluginLoadFailure()", "PluginLoadFailure")]
    [TestCase("new PluginLoadFailure(throwWhenFormatted: true)", "PluginLoadFailure")]
    [TestCase("new InvalidOperationException(\"plugin load failed\")", "System.InvalidOperationException")]
    [TestCase(
        "new ReflectionTypeLoadException([typeof(FailingExtension)], [], \"plugin load failed\")",
        "System.Reflection.ReflectionTypeLoadException"
    )]
    public void LoadExtensionsAndRegister_CollectsLoadContextWhileDiagnosticIsRetained(
        string exceptionExpression,
        string exceptionType
    )
    {
        (WeakReference context, Exception failure) = FailToLoadPlugin(exceptionExpression);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                CollectibleTypes.IsCollected(context),
                Is.True,
                "The retained diagnostic still roots the failed plugin's load context."
            );
            Assert.That(failure.ToString(), Does.Contain(exceptionType));
            Assert.That(failure.Message, Does.Contain("plugin load failed"));
            Assert.That(failure.StackTrace, Does.Contain("FailingExtension.Load"));
        }
        GC.KeepAlive(failure);
    }

    [Test]
    public void LoadExtensionsAndRegister_CollectsLoadContextAfterDiagnosticIsReleased()
    {
        Assert.That(CollectibleTypes.IsCollected(FailToLoadPluginAndReleaseDiagnostic()), Is.True);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FailToLoadPluginAndReleaseDiagnostic() =>
        FailToLoadPlugin("new PluginLoadFailure()").Context;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Context, Exception Failure) FailToLoadPlugin(string exceptionExpression)
    {
        const string pluginName = "PackageLoadFailurePlugin";
        var package = new LocalPackage { Name = pluginName };
        PackageManager manager = CreatePackageManager(out _, out ExtensionProvider provider);
        var compilation = CSharpCompilation.Create(
            pluginName,
            [
                CSharpSyntaxTree.ParseText(
                    $$"""
                    using System;
                    using System.Reflection;
                    using Beutl.Extensibility;

                    public sealed class PluginLoadFailure(bool throwWhenFormatted = false) : Exception("plugin load failed")
                    {
                        public override string ToString()
                            => throwWhenFormatted ? throw new PluginLoadFailure() : base.ToString();
                    }

                    [Export]
                    public sealed class FailingExtension : Extension
                    {
                        public override void Load(IExtensionContext context) => throw {{exceptionExpression}};
                    }
                    """
                ),
            ],
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(
                    Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")
                ),
                MetadataReference.CreateFromFile(typeof(Extension).Assembly.Location),
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
        stream.Position = 0;

        // The plugin ships no private dependencies. Its Beutl references resolve in the host.
        DirectoryInfo pluginDirectory = Directory.CreateTempSubdirectory();
        try
        {
            var loadContext = new PluginLoadContext(pluginDirectory.FullName);
            Assembly assembly = loadContext.LoadFromStream(stream);
            Type[] extensionTypes = assembly.GetExportedTypes();
            var context = new WeakReference(loadContext, trackResurrection: true);

            var failure = Assert.Catch(() =>
                manager.LoadExtensionsAndRegister(null, package, [assembly], loadContext, extensionTypes)
            );

            Assert.That(failure!.Message, Does.Contain("plugin load failed"));
            Assert.That(provider.AllExtensions, Is.Empty);
            Assert.That(manager.LoadedPackage, Is.Empty);
            return (context, failure);
        }
        finally
        {
            pluginDirectory.Delete();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LoadBuiltInExtensions_RollsBackCommandsAndSettings_AndCanRetry(bool restoreSettingsFirst)
    {
        PackageManager manager = CreatePackageManager(
            out ContextCommandManager commands,
            out ExtensionProvider provider
        );
        var first = new BuiltInViewExtension();
        var second = new SecondBuiltInViewExtension { FailOnLoad = true };
        var third = new ThirdBuiltInViewExtension();
        BuiltInViewExtension[] extensions = [first, second, third];
        int packageId = restoreSettingsFirst ? new LocalPackage().LocalId : LocalPackage.Reserved0;

        var failure = Assert.Throws<InvalidOperationException>(() =>
            manager.LoadBuiltInExtensions(packageId, extensions, restoreSettingsFirst ? extensions : null)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Message, Is.EqualTo("built-in load failed"));
            Assert.That(first.LoadCount, Is.EqualTo(1));
            Assert.That(second.LoadCount, Is.EqualTo(1));
            Assert.That(third.LoadCount, Is.Zero);
            Assert.That(first.UnloadCount, Is.EqualTo(1));
            Assert.That(second.UnloadCount, Is.EqualTo(1));
            Assert.That(third.UnloadCount, Is.Zero);
            Assert.That(provider.AllExtensions, Is.Empty);
            foreach (BuiltInViewExtension extension in extensions)
            {
                Assert.That(commands.GetDefinitions(extension.GetType()), Is.Empty);
                extension.Settings.Change();
                Assert.That(extension.Settings.SaveCount, Is.Zero, extension.GetType().Name);
            }
        }

        second.FailOnLoad = false;
        manager.LoadBuiltInExtensions(packageId, extensions, restoreSettingsFirst ? extensions : null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.AllExtensions, Is.EqualTo(extensions));
            Assert.That(manager.LoadedPackage, Is.Empty);
            foreach (BuiltInViewExtension extension in extensions)
            {
                Assert.That(commands.GetDefinitions(extension.GetType()), Has.Exactly(1).Items);
                extension.Settings.Change();
                Assert.That(extension.Settings.SaveCount, Is.EqualTo(1), extension.GetType().Name);
            }
        }
    }

    private class BuiltInViewExtension : ViewExtension
    {
        public override TrackingSettings Settings { get; } = new();
        public override IEnumerable<ContextCommandDefinition> ContextCommands => [new(GetType().Name)];
        public bool FailOnLoad { get; set; }
        public int LoadCount { get; private set; }
        public int UnloadCount { get; private set; }

        public override void Load(IExtensionContext context)
        {
            LoadCount++;
            if (FailOnLoad)
                throw new InvalidOperationException("built-in load failed");
        }

        public override void Unload(IExtensionContext context) => UnloadCount++;
    }

    private sealed class SecondBuiltInViewExtension : BuiltInViewExtension;

    private sealed class ThirdBuiltInViewExtension : BuiltInViewExtension;

    private sealed class TrackingSettings : ExtensionSettings
    {
        public int SaveCount { get; private set; }

        public void Change() => OnChanged();

        public override void Serialize(ICoreSerializationContext context)
        {
            SaveCount++;
            base.Serialize(context);
        }
    }

    [Test]
    public void LoadExtensionsAndRegister_RegistersPackage_OnSuccess()
    {
        PackageManager manager = CreatePackageManager(
            out ContextCommandManager commandManager,
            out ExtensionProvider provider
        );
        var package = new LocalPackage { Name = "Successful" };

        manager.LoadExtensionsAndRegister(
            activity: null,
            package,
            assemblies: [],
            loadContext: null,
            [typeof(SuccessfulViewExtension)]
        );

        Assert.That(SuccessfulViewExtension.LoadCount, Is.EqualTo(1));
        Assert.That(SuccessfulViewExtension.UnloadCount, Is.EqualTo(0));
        Assert.That(provider.GetExtensions<SuccessfulViewExtension>(), Has.Length.EqualTo(1));
        Assert.That(manager.LoadedPackage, Does.Contain(package));
        Assert.That(commandManager.GetDefinitions(typeof(SuccessfulViewExtension)), Is.Not.Empty);
    }

    [Test]
    public void LoadExtensionsAndRegister_RollsBackNewExtensions_WhenPackageIdAlreadyRegistered()
    {
        PackageManager manager = CreatePackageManager(
            out ContextCommandManager commandManager,
            out ExtensionProvider provider
        );
        var package = new LocalPackage { Name = "Duplicate" };

        // Pre-register the package id so AddExtensions rejects the load as a duplicate.
        provider.AddExtensions(package.LocalId, []);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            manager.LoadExtensionsAndRegister(
                activity: null,
                package,
                assemblies: [],
                loadContext: null,
                [typeof(SuccessfulViewExtension)]
            )
        );

        Assert.That(exception!.Message, Does.Contain("already registered"));
        Assert.That(SuccessfulViewExtension.LoadCount, Is.EqualTo(1));
        Assert.That(SuccessfulViewExtension.UnloadCount, Is.EqualTo(1));
        Assert.That(commandManager.GetDefinitions(typeof(SuccessfulViewExtension)), Is.Empty);
        Assert.That(manager.LoadedPackage, Is.Empty);
    }

    [Test]
    public void LoadExtensionsAndRegister_RollsBackNewExtensions_WhenPackageAlreadyTracked()
    {
        PackageManager manager = CreatePackageManager(
            out ContextCommandManager commandManager,
            out ExtensionProvider provider
        );
        var package = new LocalPackage { Name = "Tracked" };

        manager.LoadExtensionsAndRegister(
            activity: null,
            package,
            assemblies: [],
            loadContext: null,
            [typeof(SuccessfulViewExtension)]
        );

        // Drop only the provider entry. The second load rejects the already tracked package
        // before exposing its new extensions to observers.
        provider.RemoveExtensions(package.LocalId);
        SuccessfulViewExtension.Reset();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            manager.LoadExtensionsAndRegister(
                activity: null,
                package,
                assemblies: [],
                loadContext: null,
                [typeof(SuccessfulViewExtension)]
            )
        );

        Assert.That(exception!.Message, Does.Contain("already loaded"));
        Assert.That(SuccessfulViewExtension.LoadCount, Is.Zero);
        Assert.That(SuccessfulViewExtension.UnloadCount, Is.Zero);
        Assert.That(provider.GetExtensions<SuccessfulViewExtension>(), Is.Empty);
        Assert.That(commandManager.GetDefinitions(typeof(SuccessfulViewExtension)), Is.Not.Empty);
    }

    [Test]
    public void LoadExtensionsAndRegister_UnloadsTheLoadContextOfARejectedDuplicate()
    {
        PackageManager manager = CreatePackageManager(out _, out _);
        var package = new LocalPackage { Name = "DuplicateWithContext" };
        manager.LoadExtensionsAndRegister(
            activity: null,
            package,
            assemblies: [],
            loadContext: null,
            [typeof(SuccessfulViewExtension)]
        );

        // The assemblies of a second load are resolved into a collectible
        // context before the duplicate is noticed. Left loaded, that context —
        // and everything in it — stays for the life of the process.
        var loadContext = new PluginLoadContext(AppContext.BaseDirectory);
        var unloaded = false;
        loadContext.Unloading += _ => unloaded = true;

        Assert.Throws<InvalidOperationException>(() =>
            manager.LoadExtensionsAndRegister(
                activity: null,
                package,
                assemblies: [],
                loadContext: loadContext,
                [typeof(SuccessfulViewExtension)]
            )
        );

        Assert.That(unloaded, Is.True);
    }

    [Test]
    public async Task LoadExtensionsAndRegister_DoesNotExecutePluginCodeForConcurrentDuplicateLoad()
    {
        PackageManager manager = CreatePackageManager(out _, out _);
        var package = new LocalPackage { Name = "ConcurrentDuplicate" };
        using var loadStarted = new ManualResetEventSlim();
        using var releaseLoad = new ManualResetEventSlim();
        BlockingLoadViewExtension.Configure(loadStarted, releaseLoad);

        Task first = Task.Run(() =>
            manager.LoadExtensionsAndRegister(
                activity: null,
                package,
                assemblies: [],
                loadContext: null,
                [typeof(BlockingLoadViewExtension)]
            )
        );
        Assert.That(loadStarted.Wait(TimeSpan.FromSeconds(5)), Is.True);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            manager.LoadExtensionsAndRegister(
                activity: null,
                package,
                assemblies: [],
                loadContext: null,
                [typeof(SuccessfulViewExtension)]
            )
        );
        releaseLoad.Set();
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(exception!.Message, Does.Contain("loading"));
        Assert.That(SuccessfulViewExtension.LoadCount, Is.Zero);
    }

    [Test]
    public async Task LoadExtensionsAndRegister_DrainsObserverLeaseBeforeRollbackUnload()
    {
        PackageManager manager = CreatePackageManager(out _, out ExtensionProvider provider);
        var package = new LocalPackage { Name = "ObserverRollback" };
        var releaseLease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.AllExtensions.CollectionChanged += (_, _) =>
        {
            if (provider.GetExtensions<LeaseManagedMcpToolExtension>().SingleOrDefault() is { } extension)
            {
                ExtensionRegistrationLifetimes.Retire(extension, () => new ValueTask(releaseLease.Task));
            }
        };
        provider.AllExtensions.CollectionChanged += (_, _) => throw new InvalidOperationException("observer failure");

        Assert.Throws<ExtensionRegistrationNotificationException>(() =>
            manager.LoadExtensionsAndRegister(
                activity: null,
                package,
                assemblies: [],
                loadContext: null,
                [typeof(LeaseManagedMcpToolExtension)]
            )
        );

        Assert.That(LeaseManagedMcpToolExtension.UnloadCount, Is.Zero);
        releaseLease.SetResult();
        Assert.That(
            SpinWait.SpinUntil(() => LeaseManagedMcpToolExtension.UnloadCount == 1, TimeSpan.FromSeconds(5)),
            Is.True
        );
        await Task.Yield();
        Assert.That(manager.LoadedPackage, Is.Empty);
    }

    [Test]
    public async Task LoadExtensionsAndRegister_DoesNotPublishProvisionalHandler()
    {
        PackageManager manager = CreatePackageManager(out _, out ExtensionProvider provider);
        await using var handlers = new ElementSourceHandlerRegistry([], provider);
        var package = new LocalPackage { Name = "ProvisionalMaterialization" };
        bool provisionalAcquired = false;
        provider.AllExtensions.CollectionChanged += (_, args) =>
        {
            if (args.Action != NotifyCollectionChangedAction.Add)
                return;

            provisionalAcquired = handlers.TryAcquire(
                typeof(MaterializedSource),
                out IElementSourceHandlerLease? lease
            );
            if (lease is not null)
            {
                lease.Dispose();
            }
        };
        provider.AllExtensions.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add)
                throw new InvalidOperationException("observer failure after materialization");
        };

        Assert.Throws<ExtensionRegistrationNotificationException>(() =>
            manager.LoadExtensionsAndRegister(
                activity: null,
                package,
                assemblies: [],
                loadContext: null,
                [typeof(MaterializingElementSourceHandlerExtension)]
            )
        );

        Assert.That(
            SpinWait.SpinUntil(
                () => MaterializingElementSourceHandlerExtension.UnloadCount == 1,
                TimeSpan.FromSeconds(5)
            ),
            Is.True
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provisionalAcquired, Is.False);
            Assert.That(handlers.TryAcquire(typeof(MaterializedSource), out _), Is.False);
            Assert.That(manager.LoadedPackage, Is.Empty);
        }
    }

    [Test]
    public async Task LoadExtensionsAndRegister_UnloadsCommittedMaterializationOnLaterFailure()
    {
        PackageManager manager = CreatePackageManager(out _, out ExtensionProvider provider);
        await using var handlers = new ElementSourceHandlerRegistry([], provider);
        var package = new LocalPackage { Name = "CommittedMaterialization" };
        Element? retainedGraph = null;
        manager.AfterExtensionRegistration = () =>
        {
            retainedGraph = MaterializePackageGraph(handlers);
            throw new InvalidOperationException("failure after extension registration");
        };

        Assert.Throws<InvalidOperationException>(() =>
            manager.LoadExtensionsAndRegister(
                activity: null,
                package,
                assemblies: [],
                loadContext: null,
                [typeof(MaterializingElementSourceHandlerExtension)]
            )
        );

        Assert.That(
            SpinWait.SpinUntil(
                () => MaterializingElementSourceHandlerExtension.UnloadCount == 1,
                TimeSpan.FromSeconds(5)
            ),
            Is.True
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retainedGraph, Is.Not.Null);
            Assert.That(retainedGraph!.Objects.Single(), Is.TypeOf<MaterializedPackageObject>());
            Assert.That(handlers.TryAcquire(typeof(MaterializedSource), out _), Is.False);
            Assert.That(manager.LoadedPackage, Is.Empty);
        }
    }

    [Test]
    public async Task Unload_WaitsForPublicExtensionLeaseBeforeCallingExtensionUnload()
    {
        PackageManager manager = CreatePackageManager(out _, out ExtensionProvider provider);
        IExtensionProvider publicProvider = provider;
        var package = new LocalPackage { Name = "PublicLease" };
        manager.LoadExtensionsAndRegister(
            activity: null,
            package,
            assemblies: [],
            loadContext: null,
            [typeof(LeaseManagedMcpToolExtension)]
        );
        ExtensionDescriptor descriptor = publicProvider.GetDescriptors<LeaseManagedMcpToolExtension>().Single();
        Assert.That(
            publicProvider.TryAcquire(descriptor.Id, out IExtensionLease<LeaseManagedMcpToolExtension>? lease),
            Is.True
        );

        Task<bool> unload = manager.Unload(package).AsTask();
        try
        {
            await Task.Delay(100);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(unload.IsCompleted, Is.False);
                Assert.That(LeaseManagedMcpToolExtension.UnloadCount, Is.Zero);
                Assert.That(publicProvider.Extensions, Is.Empty);
                Assert.That(
                    publicProvider.TryAcquire(
                        descriptor.Id,
                        out IExtensionLease<LeaseManagedMcpToolExtension>? retiredLease
                    ),
                    Is.False
                );
                Assert.That(retiredLease, Is.Null);
            }
        }
        finally
        {
            lease!.Dispose();
        }

        Assert.That(await unload.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(LeaseManagedMcpToolExtension.UnloadCount, Is.EqualTo(1));
    }

    private static IEnumerable<TestCaseData> ExtensionKinds()
    {
        yield return new TestCaseData(
            typeof(SuccessfulViewExtension),
            (Func<int>)(() => SuccessfulViewExtension.UnloadCount)
        ).SetName("Unload_UnloadsViewExtensionsLive");
        yield return new TestCaseData(
            typeof(MaterializingElementSourceHandlerExtension),
            (Func<int>)(() => MaterializingElementSourceHandlerExtension.UnloadCount)
        ).SetName("Unload_UnloadsElementSourceHandlerExtensionsLive");
    }

    [TestCaseSource(nameof(ExtensionKinds))]
    public async Task Unload_UnloadsExtensionLive(Type extensionType, Func<int> unloadCount)
    {
        PackageManager manager = CreatePackageManager(out _, out ExtensionProvider provider);
        var package = new LocalPackage { Name = extensionType.Name };
        manager.LoadExtensionsAndRegister(activity: null, package, assemblies: [], loadContext: null, [extensionType]);

        bool unloaded = await manager.Unload(package);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unloaded, Is.True);
            Assert.That(unloadCount(), Is.EqualTo(1));
            Assert.That(provider.AllExtensions.Count(extension => extension.GetType() == extensionType), Is.Zero);
            Assert.That(manager.LoadedPackage, Does.Not.Contain(package));
        }
    }

    [Test]
    public async Task Unload_ReportsFailure_WhenTheLoadContextStaysAlive()
    {
        PackageManager manager = CreatePackageManager(out _, out _);
        var package = new LocalPackage { Name = "RetainedContext" };
        var loadContext = new PluginLoadContext(AppContext.BaseDirectory);
        manager.LoadExtensionsAndRegister(
            activity: null,
            package,
            assemblies: [],
            loadContext,
            [typeof(SuccessfulViewExtension)]
        );

        bool unloaded = await manager.Unload(package);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unloaded, Is.False);
            Assert.That(SuccessfulViewExtension.UnloadCount, Is.EqualTo(1));
            Assert.That(manager.LoadedPackage, Does.Not.Contain(package));
        }
        GC.KeepAlive(loadContext);
    }

    [Test]
    public async Task Unload_QuarantinesPackageWithoutCallingUnload_WhenRegistrationDrainFails()
    {
        PackageManager manager = CreatePackageManager(
            out ContextCommandManager commandManager,
            out ExtensionProvider provider
        );
        var package = new LocalPackage { Name = "FaultedDrain" };
        manager.LoadExtensionsAndRegister(
            activity: null,
            package,
            assemblies: [],
            loadContext: null,
            [typeof(FaultedDrainMcpToolExtension)]
        );
        FaultedDrainMcpToolExtension extension = provider.GetExtensions<FaultedDrainMcpToolExtension>().Single();
        ExtensionRegistrationLifetimes.Retire(extension, () =>
            new ValueTask(Task.FromException(new InvalidOperationException("synthetic drain failure")))
        );

        bool unloaded = await manager.Unload(package);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unloaded, Is.False);
            Assert.That(FaultedDrainMcpToolExtension.UnloadCount, Is.Zero);
            Assert.That(provider.GetExtensions<FaultedDrainMcpToolExtension>(), Is.Empty);
            Assert.That(manager.LoadedPackage, Does.Contain(package));
        }

        Assert.That(await manager.Unload(package), Is.False);
        Assert.That(FaultedDrainMcpToolExtension.UnloadCount, Is.Zero);
    }

    private static Element MaterializePackageGraph(IElementSourceHandlerRegistry handlers)
    {
        if (!handlers.TryAcquire(typeof(MaterializedSource), out IElementSourceHandlerLease? lease))
        {
            throw new InvalidOperationException("The committed element source handler was not available.");
        }

        using (lease)
        {
            var scene = new Scene(640, 480, "rollback");
            var description = new ElementDescription(MediaTime.Zero, null, 0, new MaterializedSource());
            ElementSourcePreflightResult preflight = lease
                .Handler.PreflightAsync(new ElementSourcePreflightContext(scene, description), CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            try
            {
                ElementSourceMaterializationResult materialized = lease
                    .Handler.MaterializeAsync(
                        new ElementSourceMaterializationContext(scene, description),
                        preflight.Preflight!,
                        CancellationToken.None
                    )
                    .GetAwaiter()
                    .GetResult();
                return materialized.Materialization!.PrimaryElement;
            }
            finally
            {
                preflight.Preflight!.DisposeAsync().GetAwaiter().GetResult();
            }
        }
    }

    private static PackageManager CreatePackageManager(
        out ContextCommandManager commandManager,
        out ExtensionProvider extensionProvider,
        IServiceProvider? services = null
    )
    {
        commandManager = new ContextCommandManager(new ContextCommandSettingsStore(), new NotificationService());
        extensionProvider = new ExtensionProvider(new Beutl.Configuration.ExtensionConfig());

        return new PackageManager(
            new InstalledPackageRepository(),
            extensionProvider,
            commandManager,
            apiApplication: null!,
            services: services
                ?? new EditorServiceRegistry()
                    .AddOwned<Beutl.Services.INotificationService>(() => new Beutl.Services.NotificationService())
                    .Add<Beutl.Media.FontManager>(() => TestFonts.Manager)
                    .AddOwned(() => new Beutl.Media.Decoding.DecoderRegistry(new())),
            updateConfig: new Beutl.Configuration.UpdateConfig()
        );
    }

    // Nested + private so the app's exported-type scan never picks these up; [Export] stays because
    // LoadExtension filters candidate types on it.
    [Export]
    private sealed class SuccessfulViewExtension : ViewExtension
    {
        public static int LoadCount { get; private set; }

        public static int UnloadCount { get; private set; }

        public override IEnumerable<ContextCommandDefinition> ContextCommands => [new("test.success-command")];

        public static void Reset()
        {
            LoadCount = 0;
            UnloadCount = 0;
        }

        public override void Load(IExtensionContext context)
        {
            LoadCount++;
        }

        public override void Unload(IExtensionContext context)
        {
            UnloadCount++;
        }
    }

    [Export]
    private sealed class FailingViewExtension : ViewExtension
    {
        public static int LoadCount { get; private set; }

        public static int UnloadCount { get; private set; }

        public override IEnumerable<ContextCommandDefinition> ContextCommands => [new("test.failing-command")];

        public static void Reset()
        {
            LoadCount = 0;
            UnloadCount = 0;
        }

        public override void Load(IExtensionContext context)
        {
            LoadCount++;
            throw new InvalidOperationException("boom");
        }

        public override void Unload(IExtensionContext context)
        {
            UnloadCount++;
        }
    }

    [Export]
    private sealed class FaultedDrainMcpToolExtension : McpToolExtension
    {
        public static int UnloadCount { get; private set; }

        public override IReadOnlyList<McpToolDefinition> Tools => [];

        public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public static void Reset() => UnloadCount = 0;

        public override void Unload(IExtensionContext context) => UnloadCount++;
    }

    [Export]
    private sealed class LeaseManagedMcpToolExtension : McpToolExtension
    {
        public static int UnloadCount { get; private set; }

        public override IReadOnlyList<McpToolDefinition> Tools => [];

        public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override void Unload(IExtensionContext context) => UnloadCount++;

        public static void Reset() => UnloadCount = 0;
    }

    private sealed record MaterializedSource : ElementSource;

    [Export]
    private sealed class MaterializingElementSourceHandlerExtension : ElementSourceHandlerExtension
    {
        public static int UnloadCount { get; private set; }

        public override IReadOnlyCollection<ElementSourceHandlerRegistration> Registrations { get; } =
        [new ElementSourceHandlerRegistration(new MaterializingElementSourceHandler())];

        public override void Unload(IExtensionContext context) => UnloadCount++;

        public static void Reset() => UnloadCount = 0;
    }

    private sealed class MaterializingElementSourceHandler : IElementSourceHandler
    {
        public Type SourceType => typeof(MaterializedSource);

        public ValueTask<ElementSourcePreflightResult> PreflightAsync(
            ElementSourcePreflightContext context,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(
                ElementSourcePreflightResult.Ready(MaterializedSourcePreflight.Instance, [context.Description.Layer])
            );
        }

        public ValueTask<ElementSourceMaterializationResult> MaterializeAsync(
            ElementSourceMaterializationContext context,
            IElementSourcePreflight preflight,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var element = new Element
            {
                Start = { Value = context.Description.Start },
                Length = { Value = MediaTime.FromSeconds(3) },
                ZIndex = { Value = context.Description.Layer },
            };
            element.AddObject(new MaterializedPackageObject());
            return ValueTask.FromResult(
                ElementSourceMaterializationResult.Materialized(new ElementMaterialization(element))
            );
        }
    }

    private sealed class MaterializedSourcePreflight : IElementSourcePreflight
    {
        public static MaterializedSourcePreflight Instance { get; } = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Export]
    private sealed class BlockingLoadViewExtension : ViewExtension
    {
        private static ManualResetEventSlim? s_loadStarted;
        private static ManualResetEventSlim? s_releaseLoad;

        public static void Configure(ManualResetEventSlim loadStarted, ManualResetEventSlim releaseLoad)
        {
            s_loadStarted = loadStarted;
            s_releaseLoad = releaseLoad;
        }

        public override void Load(IExtensionContext context)
        {
            s_loadStarted!.Set();
            if (!s_releaseLoad!.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The blocking extension load was not released.");
        }
    }
}

public sealed partial class MaterializedPackageObject : EngineObject;
