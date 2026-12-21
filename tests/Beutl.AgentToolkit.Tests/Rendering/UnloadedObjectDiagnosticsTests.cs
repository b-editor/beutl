using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Rendering;

// What a render says about the objects Beutl could not load: which installed package holds them and why, or the reason
// for the ones that belong to none, scoped to the time, shots, or window the render draws.
[TestFixture]
public sealed class UnloadedObjectDiagnosticsTests
{
    private const string PsdType =
        "[Beutl.Extensions.PsdTachie]Beutl.Extensions.PsdTachie.Graphics:PsdTachieDrawable";

    private const string LinesType = "[FocusLinesAssembly]FocusLines.Graphics:FocusLinesDrawable";
    private const string MissingType = "[Missing.Assembly]Missing.Namespace:MissingShape";

    private static readonly InstalledExtensionPackage s_psd = new(
        "Beutl.Extensions.PsdTachie", "0.1.15", ["Beutl.Extensions.PsdTachie"], "it uses APIs this Beutl lacks");

    private static readonly InstalledExtensionPackage s_lines = new(
        "Focus.Lines.Package", "1.2.0", ["FocusLinesAssembly", "FocusLinesHelpers"], null);

    [Test]
    public void Installed_package_type_not_found_warning_names_package_version_count_and_reason()
    {
        Scene scene = CreateScene(out Element element);
        element.AddObject(CreateFallback(PsdType));
        element.AddObject(CreateFallback(PsdType));

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTime(
            scene, MediaTime.FromSeconds(0.5), [s_psd]);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 2 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain("Beutl.Extensions.PsdTachie 0.1.15 (2 object(s); it uses APIs this Beutl lacks)"));
            Assert.That(warnings[0], Does.Not.Contain("not installed"));
        });
    }

    [Test]
    public void Unknown_type_not_found_warning_counts_objects_without_an_installed_package()
    {
        Scene scene = CreateScene(out Element element);
        element.AddObject(CreateFallback(MissingType));

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTime(
            scene, MediaTime.FromSeconds(0.5), [s_psd]);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 1 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain("1 object(s) with type not found (TypeNotFound: a newer version of Beutl or an extension that is not installed)"));
            Assert.That(warnings[0], Does.Not.Contain("Beutl.Extensions.PsdTachie"));
        });
    }

    [Test]
    public void Mixed_installed_and_unknown_type_not_found_objects_are_named_together()
    {
        Scene scene = CreateScene(out Element element);
        element.AddObject(CreateFallback(PsdType));
        element.AddObject(CreateFallback(LinesType));
        element.AddObject(CreateFallback(MissingType));

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTime(
            scene, MediaTime.FromSeconds(0.5), [s_psd, s_lines]);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 3 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain("Beutl.Extensions.PsdTachie 0.1.15 (1 object(s); it uses APIs this Beutl lacks)"));
            Assert.That(
                warnings[0],
                Does.Contain("Focus.Lines.Package 1.2.0 (1 object(s); its types could not be loaded here:"));
            Assert.That(warnings[0], Does.Contain("1 object(s) with type not found (TypeNotFound:"));
        });
    }

    [Test]
    public void Non_type_not_found_reasons_are_counted_by_reason_without_naming_a_package()
    {
        Scene scene = CreateScene(out Element element);
        element.AddObject(CreateFallback(PsdType, FallbackReason.DeserializationFailed, "bad value"));
        element.AddObject(CreateFallback(PsdType, FallbackReason.DeserializationFailed, "bad value"));

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTime(
            scene, MediaTime.FromSeconds(0.5), [s_psd]);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 2 object(s) Beutl could not load:"));
            Assert.That(warnings[0], Does.Contain("2 object(s) could not be deserialized (DeserializationFailed)"));
            Assert.That(warnings[0], Does.Not.Contain("Beutl.Extensions.PsdTachie"));
        });
    }

    [Test]
    public void Disabled_and_out_of_range_elements_are_excluded_from_the_render_time_scope()
    {
        Scene scene = CreateScene(out Element active);
        active.AddObject(CreateFallback("[Missing.Active]Active:Thing"));
        Element disabled = AddElement(scene, 0, 1, enabled: false);
        disabled.AddObject(CreateFallback("[Missing.Disabled]Disabled:Thing"));
        Element outside = AddElement(scene, 2, 1);
        outside.AddObject(CreateFallback("[Missing.Outside]Outside:Thing"));
        InstalledExtensionPackage[] packages =
        [
            Package("Test.Active", "Missing.Active"),
            Package("Test.Disabled", "Missing.Disabled"),
            Package("Test.Outside", "Missing.Outside"),
        ];

        IReadOnlyList<string> inside = UnloadedObjectDiagnostics.CollectForTime(
            scene, MediaTime.FromSeconds(0.5), packages);
        IReadOnlyList<string> between = UnloadedObjectDiagnostics.CollectForTime(
            scene, MediaTime.FromSeconds(1.5), packages);
        IReadOnlyList<string> later = UnloadedObjectDiagnostics.CollectForTime(
            scene, MediaTime.FromSeconds(2.5), packages);

        Assert.Multiple(() =>
        {
            Assert.That(inside, Has.Count.EqualTo(1));
            Assert.That(inside[0], Does.Contain("Test.Active 1.0.0 (1 object(s);"));
            Assert.That(inside[0], Does.Not.Contain("Test.Disabled").And.Not.Contain("Test.Outside"));
            Assert.That(between, Is.Empty);
            Assert.That(later, Has.Count.EqualTo(1));
            Assert.That(later[0], Does.Contain("Test.Outside 1.0.0 (1 object(s);"));
            Assert.That(later[0], Does.Not.Contain("Test.Disabled").And.Not.Contain("Test.Active"));
        });
    }

    [Test]
    public void Storyboard_scope_counts_an_element_once_though_many_shots_overlap_it()
    {
        Scene scene = CreateScene(out Element element);
        element.AddObject(CreateFallback(PsdType));

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTimes(
            scene,
            [MediaTime.FromSeconds(0.1), MediaTime.FromSeconds(0.5), MediaTime.FromSeconds(0.9)],
            [s_psd]);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 1 object(s) Beutl could not load:"));
            Assert.That(warnings[0], Does.Contain("Beutl.Extensions.PsdTachie 0.1.15 (1 object(s);"));
        });
    }

    [Test]
    public void Export_window_scope_includes_only_enabled_elements_overlapping_the_scene_window()
    {
        var scene = new Scene(160, 90, "window")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "Scene.scene")),
            Start = { Value = MediaTime.FromSeconds(10) },
            Duration = { Value = MediaTime.FromSeconds(2) },
        };
        Element included = AddElement(scene, 10, 1);
        included.AddObject(CreateFallback("[Missing.Included]Included:Thing"));
        Element before = AddElement(scene, 9, 1);
        before.AddObject(CreateFallback("[Missing.Before]Before:Thing"));
        Element after = AddElement(scene, 12, 1);
        after.AddObject(CreateFallback("[Missing.After]After:Thing"));
        Element disabled = AddElement(scene, 10, 2, enabled: false);
        disabled.AddObject(CreateFallback("[Missing.Disabled]Disabled:Thing"));
        InstalledExtensionPackage[] packages =
        [
            Package("Test.Included", "Missing.Included"),
            Package("Test.Before", "Missing.Before"),
            Package("Test.After", "Missing.After"),
            Package("Test.Disabled", "Missing.Disabled"),
        ];

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 1 object(s) Beutl could not load:"));
            Assert.That(warnings[0], Does.Contain("Test.Included 1.0.0 (1 object(s);"));
            Assert.That(
                warnings[0],
                Does.Not.Contain("Test.Before").And.Not.Contain("Test.After").And.Not.Contain("Test.Disabled"));
        });
    }

    [Test]
    public void Empty_scene_has_no_unloaded_object_warning()
    {
        var scene = new Scene(160, 90, "empty")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "Scene.scene")),
            Duration = { Value = MediaTime.FromSeconds(2) },
        };

        Assert.Multiple(() =>
        {
            Assert.That(UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.Zero, []), Is.Empty);
            Assert.That(UnloadedObjectDiagnostics.CollectForTimes(scene, [MediaTime.Zero], []), Is.Empty);
            Assert.That(UnloadedObjectDiagnostics.CollectForWindow(scene, []), Is.Empty);
        });
    }

    [Test]
    public void Fallback_on_a_scene_input_is_reported_though_it_lives_outside_scene_children()
    {
        var scene = new Scene(160, 90, "input")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "Scene.scene")),
            Duration = { Value = MediaTime.FromSeconds(2) },
        };
        var input = new SceneInput { Name = { Value = "Input" } };
        input.Holder.Value = CreateFallback(MissingType);
        scene.Inputs.Add(input);

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.Zero, []);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 1 object(s) Beutl could not load:"));
            Assert.That(warnings[0], Does.Contain("1 object(s) with type not found (TypeNotFound:"));
        });
    }

    [Test]
    public void Suppressed_recovery_incidents_are_reported_with_their_reasons()
    {
        Scene scene = CreateScene(out Element element);
        element.AddObject(new RectShape());
        element.SuppressedStorageSource = new SuppressedStorageSource(
            [],
            element.Uri!,
            HasNonFallbackIncidents: true,
            RecoveryIncidents:
            [
                new SuppressedRecoveryIncident(nameof(FallbackReason.TypeNotFound), PsdType, null),
                new SuppressedRecoveryIncident(nameof(FallbackReason.DeserializationFailed), null, "bad value"),
            ]);

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTime(
            scene, MediaTime.FromSeconds(0.5), [s_psd]);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 2 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain("Beutl.Extensions.PsdTachie 0.1.15 (1 object(s); it uses APIs this Beutl lacks)"));
            Assert.That(warnings[0], Does.Contain("1 object(s) could not be deserialized (DeserializationFailed)"));
        });
    }

    private static Scene CreateScene(out Element element)
    {
        var scene = new Scene(160, 90, "unloaded")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "Scene.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        element = AddElement(scene, 0, 1);
        return scene;
    }

    private static Element AddElement(Scene scene, double startSeconds, double lengthSeconds, bool enabled = true)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(startSeconds) },
            Length = { Value = MediaTime.FromSeconds(lengthSeconds) },
            IsEnabled = { Value = enabled },
            Uri = new Uri(Path.Combine(
                Path.GetDirectoryName(scene.Uri!.LocalPath)!,
                $"element-{Guid.NewGuid():N}.belm")),
        };
        scene.Children.Add(element);
        return element;
    }

    private static FallbackDrawable CreateFallback(
        string typeName,
        FallbackReason reason = FallbackReason.TypeNotFound,
        string? message = null)
    {
        return new FallbackDrawable
        {
            Json = new JsonObject { ["$type"] = typeName },
            Reason = reason,
            ErrorMessage = message,
        };
    }

    private static InstalledExtensionPackage Package(string name, string assembly)
    {
        return new InstalledExtensionPackage(name, "1.0.0", [assembly], null);
    }
}
