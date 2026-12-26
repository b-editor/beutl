using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Dock.Model.Controls;
using Dock.Model.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// A development build of an extension reloads into the running editor: its effect in the scene and its tool tab come
// back as the new build with their state, the other tabs stay, and the old build goes (b-editor/beutl#5386). The two
// builds are compiled here with Roslyn.
[TestFixture, NonParallelizable]
public sealed class DevelopmentExtensionReloadTests
{
    internal const string Name = "DevProbe";

    private const string Source = """
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Reactive.Bindings;

namespace DevProbe;

public sealed class ProbeEffect : ColorShift
{
    public const string BuildVersion = "@VERSION@";

    public ProbeEffect() => ScanProperties<ProbeEffect>();

    public IProperty<int> Level { get; } = Property.CreateValue(0);
}

[Export]
public sealed class ProbeTabExtension : ToolTabExtension
{
    public ProbeTabExtension()
    {
        @CTOR@
    }

    public override string Name => "DevProbeTab";

    public override bool CanMultiple => false;

    public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
    {
        control = new TextBlock { Text = ProbeEffect.BuildVersion };
        return true;
    }

    public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
    {
        context = new ProbeTabContext(this);
        return true;
    }
}

public sealed class ProbeTabContext(ProbeTabExtension extension) : IToolContext
{
    public int Counter { get; set; }

    public string BuildVersion => ProbeEffect.BuildVersion;

    public ToolTabExtension Extension => extension;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

    public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>("Dev probe");

    public void ReadFromJson(JsonObject json) => Counter = (int?)json["Counter"] ?? 0;

    public void WriteToJson(JsonObject json) => json["Counter"] = Counter;

    public object? GetService(Type serviceType) => null;

    public void Dispose()
    {
    }
}
""";

    [AvaloniaTest]
    public async Task A_development_build_reloads_with_the_editor_open()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"dev-reload-{Guid.NewGuid():N}");
        string build1 = Compile(root, "v1");
        string build2 = Compile(root, "v2");
        PackageManager packages = CreatePackageManager();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("dev-reload");
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1200,
            Height = 700,
        };
        var reloader = new DevelopmentExtensionReloader(
            packages,
            new InstalledPackageRepository(),
            TestShell.Editor,
            notifications: null,
            Path.Combine(root, "dev")
        )
        {
            // The windows of a headless test render, and its dispatcher runs the auto-save's progress reports, only
            // when told.
            WaitForViews = () =>
            {
                HeadlessTestHelpers.Settle();
                HeadlessTestHelpers.Render();
                return Task.Delay(50);
            },
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            DevelopmentReloadReport first = await reloader.ReloadAsync(build1);
            Assert.That(first.FirstLoad, Is.True);
            (WeakReference oldContext, string[] othersBefore) = await UseBuildAsync(packages, editor);
            HeadlessTestHelpers.Render(3);

            DevelopmentReloadReport report = await reloader.ReloadAsync(build2);
            HeadlessTestHelpers.Render(3);

            FilterEffect effect = (
                (FilterEffectGroup)scene.Children.Single().Objects.OfType<RectShape>().Single().FilterEffect.Value!
            ).Children.Single();
            IToolContext tab = editor
                .DockHost.Factory.EnumerateTools()
                .Single(tool => tool.ToolContext.Extension.Name == "DevProbeTab")
                .ToolContext;
            Assert.Multiple(() =>
            {
                Assert.That(report.FirstLoad, Is.False);
                Assert.That(report.LoadError, Is.Null);
                Assert.That(report.OldBuildCollected, Is.True, "The old build must go while the editor stays shown.");
                Assert.That(report.ObjectsTakenOut, Is.EqualTo(1));
                Assert.That(report.ObjectsPutBack, Is.EqualTo(1));
                Assert.That(report.TabsReopened, Is.EqualTo(1));
                Assert.That(report.HistoriesCleared, Is.Positive);
                Assert.That(oldContext.IsAlive, Is.False);
                Assert.That(effect.GetType().GetField("BuildVersion")!.GetRawConstantValue(), Is.EqualTo("v2"));
                Assert.That(((IProperty)effect.GetType().GetProperty("Level")!.GetValue(effect)!).Value, Is.EqualTo(5));
                Assert.That(tab.GetType().GetProperty("BuildVersion")!.GetValue(tab), Is.EqualTo("v2"));
                Assert.That(tab.GetType().GetProperty("Counter")!.GetValue(tab), Is.EqualTo(7));
                Assert.That(OtherToolIds(editor), Is.EqualTo(othersBefore), "The other tabs stay as they were.");
            });
        }
        finally
        {
            window.Close();
            foreach (LocalPackage loaded in packages.FindLoadedPackage(Name))
                await packages.Unload(loaded);
            HeadlessTestHelpers.Settle();
        }
    }

    // A build that fails to load leaves the objects as fallbacks and reports the error; a fixed build puts them back.
    [AvaloniaTest]
    public async Task A_build_that_fails_to_load_keeps_the_fallbacks_until_a_fixed_one()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"dev-reload-broken-{Guid.NewGuid():N}");
        string build1 = Compile(root, "v1");
        string broken = Compile(root, "v2", broken: true);
        string fixedBuild = Compile(root, "v3");
        PackageManager packages = CreatePackageManager();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("dev-reload-broken");
        var reloader = new DevelopmentExtensionReloader(
            packages,
            new InstalledPackageRepository(),
            TestShell.Editor,
            notifications: null,
            Path.Combine(root, "dev")
        )
        {
            WaitForViews = () =>
            {
                HeadlessTestHelpers.Settle();
                return Task.Delay(50);
            },
        };
        try
        {
            await reloader.ReloadAsync(build1);
            await UseBuildAsync(packages, editor);

            DevelopmentReloadReport failed = await reloader.ReloadAsync(broken);
            DevelopmentReloadReport failedAgain = await reloader.ReloadAsync(broken);
            FilterEffect afterFailure = Effect(scene);
            // The next start loads the last build that loaded, however many failed since.
            string atStartup = DevelopmentExtensions.GetLatest(Path.Combine(root, "dev")).Single().InstalledPath;
            bool startupBuildExists = File.Exists(Path.Combine(atStartup, $"{Name}.dll"));
            DevelopmentReloadReport fixedReport = await reloader.ReloadAsync(fixedBuild);
            FilterEffect afterFix = Effect(scene);

            Assert.Multiple(() =>
            {
                Assert.That(failed.LoadError, Is.Not.Null);
                Assert.That(failed.TabsMissing, Is.EqualTo(new[] { "DevProbeTab" }));
                Assert.That(failedAgain.LoadError, Is.Not.Null);
                Assert.That(startupBuildExists, Is.True);
                Assert.That(atStartup, Does.Not.StartWith(failed.LoadedFrom).And.Not.StartWith(failedAgain.LoadedFrom));
                Assert.That(afterFailure, Is.TypeOf<FallbackFilterEffect>());
                Assert.That(fixedReport.LoadError, Is.Null);
                Assert.That(fixedReport.ObjectsPutBack, Is.EqualTo(1));
                Assert.That(afterFix.GetType().GetField("BuildVersion")!.GetRawConstantValue(), Is.EqualTo("v3"));
                Assert.That(
                    ((IProperty)afterFix.GetType().GetProperty("Level")!.GetValue(afterFix)!).Value,
                    Is.EqualTo(5)
                );
            });
        }
        finally
        {
            foreach (LocalPackage loaded in packages.FindLoadedPackage(Name))
                await packages.Unload(loaded);
            HeadlessTestHelpers.Settle();
        }
    }

    // Removing a loaded build from the settings unloads it with no build after it: its effect stays as a fallback, its
    // tab closes, its copies go, and it does not load at the next start (b-editor/beutl#5431).
    [AvaloniaTest]
    public async Task A_removed_build_unloads_and_no_longer_loads_at_startup()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"dev-remove-{Guid.NewGuid():N}");
        string build = Compile(root, "v1");
        string developmentRoot = Path.Combine(root, "dev");
        PackageManager packages = CreatePackageManager();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("dev-remove");
        var reloader = new DevelopmentExtensionReloader(
            packages,
            new InstalledPackageRepository(),
            TestShell.Editor,
            notifications: null,
            developmentRoot
        )
        {
            WaitForViews = () =>
            {
                HeadlessTestHelpers.Settle();
                return Task.Delay(50);
            },
        };
        try
        {
            await reloader.ReloadAsync(build);
            (WeakReference context, string[] others) = await UseBuildAsync(packages, editor);

            DevelopmentRemoveReport report = await reloader.RemoveAsync(Name);
            DevelopmentRemoveReport again = await reloader.RemoveAsync(Name);

            Assert.Multiple(() =>
            {
                Assert.That(report.WasLoaded, Is.True);
                Assert.That(report.ObjectsTakenOut, Is.EqualTo(1));
                Assert.That(report.TabsClosed, Is.EqualTo(1));
                Assert.That(report.HistoriesCleared, Is.Positive);
                Assert.That(report.OldBuildCollected, Is.True);
                Assert.That(context.IsAlive, Is.False);
                Assert.That(Effect(scene), Is.TypeOf<FallbackFilterEffect>());
                Assert.That(packages.FindLoadedPackage(Name), Is.Empty);
                Assert.That(OtherToolIds(editor), Is.EqualTo(others), "The other tabs stay as they were.");
                Assert.That(
                    editor
                        .DockHost.Factory.EnumerateTools()
                        .Any(tool => tool.ToolContext.Extension.Name == "DevProbeTab"),
                    Is.False
                );
                Assert.That(DevelopmentExtensions.List(developmentRoot), Is.Empty);
                Assert.That(Directory.Exists(Path.Combine(developmentRoot, Name)), Is.False);
                Assert.That(again.WasLoaded, Is.False, "Removing it again finds nothing to unload.");
            });
        }
        finally
        {
            foreach (LocalPackage loaded in packages.FindLoadedPackage(Name))
                await packages.Unload(loaded);
            HeadlessTestHelpers.Settle();
        }
    }

    // An effect deleted from the scene lives on in the undo history, whose undo would bring the old build back and which
    // keeps it loaded. A reload clears that history too (b-editor/beutl#5442).
    [AvaloniaTest]
    public async Task A_reload_clears_a_history_that_holds_a_deleted_object_of_the_build()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"dev-reload-deleted-{Guid.NewGuid():N}");
        string build1 = Compile(root, "v1");
        string build2 = Compile(root, "v2");
        PackageManager packages = CreatePackageManager();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("dev-reload-deleted");
        var reloader = new DevelopmentExtensionReloader(
            packages,
            new InstalledPackageRepository(),
            TestShell.Editor,
            notifications: null,
            Path.Combine(root, "dev")
        )
        {
            WaitForViews = () =>
            {
                HeadlessTestHelpers.Settle();
                return Task.Delay(50);
            },
        };
        try
        {
            await reloader.ReloadAsync(build1);
            (WeakReference context, _) = await UseBuildAsync(packages, editor);
            DeleteEffect(scene, editor);
            bool couldUndo = editor.HistoryManager.CanUndo;

            DevelopmentReloadReport report = await reloader.ReloadAsync(build2);

            Assert.Multiple(() =>
            {
                Assert.That(couldUndo, Is.True, "The deletion is in the history.");
                Assert.That(report.ObjectsTakenOut, Is.Zero, "No object of the build is left in the scene.");
                Assert.That(report.HistoriesCleared, Is.EqualTo(1));
                Assert.That(report.OldBuildCollected, Is.True);
                Assert.That(context.IsAlive, Is.False);
                Assert.That(editor.HistoryManager.CanUndo, Is.False, "Undo cannot bring the old build's effect back.");
            });
        }
        finally
        {
            foreach (LocalPackage loaded in packages.FindLoadedPackage(Name))
                await packages.Unload(loaded);
            HeadlessTestHelpers.Settle();
        }
    }

    // Deletes the effect as an edit, which the history records. No local keeps it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DeleteEffect(Scene scene, EditViewModel editor)
    {
        var group = (FilterEffectGroup)scene.Children.Single().Objects.OfType<RectShape>().Single().FilterEffect.Value!;
        group.Children.RemoveAt(0);
        editor.HistoryManager.Commit();
    }

    private static FilterEffect Effect(Scene scene) =>
        (
            (FilterEffectGroup)scene.Children.Single().Objects.OfType<RectShape>().Single().FilterEffect.Value!
        ).Children.Single();

    // Uses build 1: its effect in a shape of the scene, with Level 5, and its tool tab, with Counter 7. No local holds
    // the build across an await, which would keep it alive in this method's state.
    private static async Task<(WeakReference Context, string[] Others)> UseBuildAsync(
        PackageManager packages,
        EditViewModel editor
    )
    {
        await TestShell.AddElementAsync(editor, () => CreateShape(packages), MediaTime.Zero, MediaTime.FromSeconds(2));
        return OpenTabAndSelect(packages, editor);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static RectShape CreateShape(PackageManager packages)
    {
        Assembly assembly = packages.GetLoadContext(packages.FindLoadedPackage(Name).Single())!.Assemblies.Single();
        var effect = (FilterEffect)Activator.CreateInstance(assembly.GetType("DevProbe.ProbeEffect")!)!;
        ((IProperty)effect.GetType().GetProperty("Level")!.GetValue(effect)!).Value = 5;
        var shape = new RectShape();
        ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Add(effect);
        return shape;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Context, string[] Others) OpenTabAndSelect(
        PackageManager packages,
        EditViewModel editor
    )
    {
        AssemblyLoadContext context = packages.GetLoadContext(packages.FindLoadedPackage(Name).Single())!;
        Assembly assembly = context.Assemblies.Single();
        FilterEffect effect = (
            (FilterEffectGroup)editor.Scene.Children.Single().Objects.OfType<RectShape>().Single().FilterEffect.Value!
        ).Children.Single();
        editor.GetRequiredService<IEditorSelection>().Select(effect);

        var extension = TestShell
            .Extensions.AllExtensions.OfType<ToolTabExtension>()
            .Single(candidate => candidate.GetType().Assembly == assembly);
        Assert.That(
            editor.DockHost.OpenToolTabFromExtension(
                extension,
                editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Right)
            ),
            Is.True
        );
        IToolContext tab = editor
            .DockHost.Factory.EnumerateTools()
            .Single(tool => tool.ToolContext.Extension == extension)
            .ToolContext;
        tab.GetType().GetProperty("Counter")!.SetValue(tab, 7);
        HeadlessTestHelpers.Settle();
        return (new WeakReference(context, trackResurrection: true), OtherToolIds(editor));
    }

    private static string[] OtherToolIds(EditViewModel editor) =>
        [
            .. editor
                .DockHost.Factory.EnumerateTools()
                .Where(tool => tool.ToolContext.Extension.Name != "DevProbeTab")
                .Select(tool => tool.Id),
        ];

    // Compiles a build of the probe extension into its own build output folder.
    internal static string Compile(string root, string version, bool broken = false)
    {
        string output = Path.Combine(root, "builds", version);
        Directory.CreateDirectory(output);
        MetadataReference[] references =
        [
            .. AppDomain
                .CurrentDomain.GetAssemblies()
                .Where(assembly => !assembly.IsDynamic && assembly.Location.Length > 0)
                .Select(assembly => MetadataReference.CreateFromFile(assembly.Location)),
        ];
        CSharpCompilation compilation = CSharpCompilation.Create(
            Name,
            [
                CSharpSyntaxTree.ParseText(
                    Source
                        .Replace("@VERSION@", version)
                        .Replace("@CTOR@", broken ? "throw new InvalidOperationException(\"Broken build.\");" : ""),
                    new CSharpParseOptions(LanguageVersion.Latest)
                ),
            ],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(Path.Combine(output, $"{Name}.dll"));
        Assert.That(
            result.Success,
            Is.True,
            string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
        );
        return output;
    }

    internal static PackageManager CreatePackageManager()
    {
        string files = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"dev-reload-files-{Guid.NewGuid():N}");
        Directory.CreateDirectory(files);
        return new PackageManager(
            new InstalledPackageRepository(),
            TestShell.Extensions,
            new ContextCommandManager(
                new ContextCommandSettingsStore(Path.Combine(files, "keymap.json")),
                new NotificationService()
            ),
            apiApplication: null!,
            services: new ServiceCollection().BuildServiceProvider(),
            updateConfig: new UpdateConfig(),
            settingsStore: new ExtensionSettingsStore(Path.Combine(files, "extensionsSettings.json"))
        );
    }
}
