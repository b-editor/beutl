using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Audio;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Rendering;

// What a render says about the objects Beutl could not load: which installed package holds them and why, or the reason
// for the ones that belong to none, scoped to the time, shots, or window the render draws.
[TestFixture]
public sealed class UnloadedObjectDiagnosticsTests
{
    private const string PsdType = "[Beutl.Extensions.PsdTachie]Beutl.Extensions.PsdTachie.Graphics:PsdTachieDrawable";

    private const string LinesType = "[FocusLinesAssembly]FocusLines.Graphics:FocusLinesDrawable";
    private const string MissingType = "[Missing.Assembly]Missing.Namespace:MissingShape";

    private static readonly InstalledExtensionPackage s_psd = new(
        "Beutl.Extensions.PsdTachie",
        "0.1.15",
        ["Beutl.Extensions.PsdTachie"],
        "it uses APIs this Beutl lacks"
    );

    private static readonly InstalledExtensionPackage s_lines = new(
        "Focus.Lines.Package",
        "1.2.0",
        ["FocusLinesAssembly", "FocusLinesHelpers"],
        null
    );

    [Test]
    public void Installed_package_type_not_found_warning_names_package_version_count_and_reason()
    {
        Scene scene = CreateScene(out Element element);
        element.AddObject(CreateFallback(PsdType));
        element.AddObject(CreateFallback(PsdType));

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTime(
            scene,
            MediaTime.FromSeconds(0.5),
            [s_psd]
        );

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 2 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain("Beutl.Extensions.PsdTachie 0.1.15 (2 object(s); it uses APIs this Beutl lacks)")
            );
            Assert.That(warnings[0], Does.Not.Contain("not installed"));
        });
    }

    [Test]
    public void Unknown_type_not_found_warning_counts_objects_without_an_installed_package()
    {
        Scene scene = CreateScene(out Element element);
        element.AddObject(CreateFallback(MissingType));

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTime(
            scene,
            MediaTime.FromSeconds(0.5),
            [s_psd]
        );

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 1 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain(
                    "1 object(s) with type not found (TypeNotFound: a newer version of Beutl or an extension that is not installed)"
                )
            );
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
            scene,
            MediaTime.FromSeconds(0.5),
            [s_psd, s_lines]
        );

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 3 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain("Beutl.Extensions.PsdTachie 0.1.15 (1 object(s); it uses APIs this Beutl lacks)")
            );
            Assert.That(
                warnings[0],
                Does.Contain("Focus.Lines.Package 1.2.0 (1 object(s); its types could not be loaded here:")
            );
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
            scene,
            MediaTime.FromSeconds(0.5),
            [s_psd]
        );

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
            scene,
            MediaTime.FromSeconds(0.5),
            packages
        );
        IReadOnlyList<string> between = UnloadedObjectDiagnostics.CollectForTime(
            scene,
            MediaTime.FromSeconds(1.5),
            packages
        );
        IReadOnlyList<string> later = UnloadedObjectDiagnostics.CollectForTime(
            scene,
            MediaTime.FromSeconds(2.5),
            packages
        );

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
            [s_psd]
        );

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
                Does.Not.Contain("Test.Before").And.Not.Contain("Test.After").And.Not.Contain("Test.Disabled")
            );
        });
    }

    // A scene that starts between two frames is exported from the nearest one (#6258), so what ends before it is not.
    [Test]
    public void Export_window_scope_begins_at_the_first_exported_frame()
    {
        var scene = new Scene(160, 90, "window-start")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "Scene.scene")),
            // 0.7 frames after frame 0 at 30 fps, so the export begins at frame 1.
            Start = { Value = new MediaTime(MediaTime.FromFrames(1, new Rational(30)).Flicks * 7 / 10) },
            Duration = { Value = MediaTime.FromSeconds(1) },
        };
        Element before = AddElement(scene, 0, 1.0 / 30);
        before.AddObject(CreateFallback("[Missing.Before]Before:Thing"));

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForWindow(
            scene,
            [Package("Test.Before", "Missing.Before")]
        );

        Assert.That(warnings, Is.Empty);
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
            ]
        );

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTime(
            scene,
            MediaTime.FromSeconds(0.5),
            [s_psd]
        );

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 2 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain("Beutl.Extensions.PsdTachie 0.1.15 (1 object(s); it uses APIs this Beutl lacks)")
            );
            Assert.That(warnings[0], Does.Contain("1 object(s) could not be deserialized (DeserializationFailed)"));
        });
    }

    [Test]
    public void Video_muted_layer_excludes_graphics_fallbacks_but_keeps_audio_fallbacks_for_export()
    {
        Scene scene = CreateScene(out Element element);
        element.ZIndex.Value = 1;
        element.AddObject(CreateFallback("[Missing.Video]Video:Thing"));
        element.AddObject(CreateFallbackSound("[Missing.Audio]Audio:Thing"));
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsVideoMuted = { Value = true } });
        InstalledExtensionPackage[] packages =
        [
            Package("Test.Video", "Missing.Video"),
            Package("Test.Audio", "Missing.Audio"),
        ];

        IReadOnlyList<string> still = UnloadedObjectDiagnostics.CollectForTime(
            scene,
            MediaTime.FromSeconds(0.5),
            packages
        );
        IReadOnlyList<string> board = UnloadedObjectDiagnostics.CollectForTimes(
            scene,
            [MediaTime.FromSeconds(0.5)],
            packages
        );
        IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);

        Assert.Multiple(() =>
        {
            Assert.That(still, Is.Empty);
            Assert.That(board, Is.Empty);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.Audio 1.0.0 (1 object(s);"));
            Assert.That(export[0], Does.Not.Contain("Test.Video"));
        });
    }

    [Test]
    public void Audio_muted_layer_keeps_graphics_fallbacks_and_excludes_audio_fallbacks()
    {
        Scene scene = CreateScene(out Element element);
        element.ZIndex.Value = 2;
        element.AddObject(CreateFallback("[Missing.Video]Video:Thing"));
        element.AddObject(CreateFallbackSound("[Missing.Audio]Audio:Thing"));
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsAudioMuted = { Value = true } });
        InstalledExtensionPackage[] packages =
        [
            Package("Test.Video", "Missing.Video"),
            Package("Test.Audio", "Missing.Audio"),
        ];

        IReadOnlyList<string> still = UnloadedObjectDiagnostics.CollectForTime(
            scene,
            MediaTime.FromSeconds(0.5),
            packages
        );
        IReadOnlyList<string> board = UnloadedObjectDiagnostics.CollectForTimes(
            scene,
            [MediaTime.FromSeconds(0.5)],
            packages
        );
        IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);

        Assert.Multiple(() =>
        {
            Assert.That(still, Has.Count.EqualTo(1));
            Assert.That(still[0], Does.Contain("Test.Video 1.0.0 (1 object(s);"));
            Assert.That(still[0], Does.Not.Contain("Test.Audio"));
            Assert.That(board, Has.Count.EqualTo(1));
            Assert.That(board[0], Does.Contain("Test.Video 1.0.0 (1 object(s);"));
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.Video 1.0.0 (1 object(s);"));
            Assert.That(export[0], Does.Not.Contain("Test.Audio"));
        });
    }

    [Test]
    public void Solo_layer_excludes_non_solo_and_unlayered_elements_and_honors_video_mute()
    {
        Scene scene = CreateScene(out Element soloElement);
        soloElement.ZIndex.Value = 1;
        soloElement.AddObject(CreateFallback("[Missing.Solo]Solo:Thing"));
        Element otherElement = AddElement(scene, 0, 1);
        otherElement.ZIndex.Value = 2;
        otherElement.AddObject(CreateFallback("[Missing.Other]Other:Thing"));
        Element unlayeredElement = AddElement(scene, 0, 1);
        unlayeredElement.ZIndex.Value = 3;
        unlayeredElement.AddObject(CreateFallback("[Missing.Unlayered]Unlayered:Thing"));

        TimelineLayer soloLayer = new() { ZIndex = { Value = 1 }, IsSolo = { Value = true } };
        scene.Layers.Add(soloLayer);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 } });
        InstalledExtensionPackage[] packages =
        [
            Package("Test.Solo", "Missing.Solo"),
            Package("Test.Other", "Missing.Other"),
            Package("Test.Unlayered", "Missing.Unlayered"),
        ];

        IReadOnlyList<string> soloActive = UnloadedObjectDiagnostics.CollectForTime(
            scene,
            MediaTime.FromSeconds(0.5),
            packages
        );
        soloLayer.IsVideoMuted.Value = true;
        IReadOnlyList<string> soloMuted = UnloadedObjectDiagnostics.CollectForTime(
            scene,
            MediaTime.FromSeconds(0.5),
            packages
        );

        Assert.Multiple(() =>
        {
            Assert.That(soloActive, Has.Count.EqualTo(1));
            Assert.That(soloActive[0], Does.Contain("Test.Solo 1.0.0 (1 object(s);"));
            Assert.That(soloActive[0], Does.Not.Contain("Test.Other").And.Not.Contain("Test.Unlayered"));
            Assert.That(soloMuted, Is.Empty);
        });
    }

    [TestCase(false, TestName = "Embedded_scene_drawable_reports_unloaded_objects_via_direct_value")]
    [TestCase(true, TestName = "Embedded_scene_drawable_reports_unloaded_objects_via_reference_expression")]
    public void Embedded_scene_drawable_reports_unloaded_objects_with_offsets_and_inner_mute(bool useReference)
    {
        var project = new Project();
        var outer = new Scene(160, 90, "outer")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "Outer.scene")),
            Duration = { Value = MediaTime.FromSeconds(6) },
        };
        var inner = new Scene(160, 90, "inner")
        {
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(outer.Uri.LocalPath)!, "Inner.scene")),
            Start = { Value = MediaTime.FromSeconds(10) },
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        project.Items.Add(outer);
        project.Items.Add(inner);

        Element innerActive = AddElement(inner, 12, 1);
        innerActive.ZIndex.Value = 0;
        innerActive.AddObject(CreateFallback("[Missing.Inner]Inner:Thing"));
        Element innerMuted = AddElement(inner, 12, 1);
        innerMuted.ZIndex.Value = 1;
        innerMuted.AddObject(CreateFallback("[Missing.InnerMuted]InnerMuted:Thing"));
        inner.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsVideoMuted = { Value = true } });

        var embed = new SceneDrawable { OffsetPosition = { Value = MediaTime.FromSeconds(1.5) } };
        if (useReference)
        {
            embed.ReferencedScene.Expression = new ReferenceExpression<Scene?>(inner.Id.Value);
        }
        else
        {
            embed.ReferencedScene.Value = inner;
        }

        Element outerElement = AddElement(outer, 1, 3);
        outerElement.AddObject(embed);

        InstalledExtensionPackage[] packages =
        [
            Package("Test.Inner", "Missing.Inner"),
            Package("Test.InnerMuted", "Missing.InnerMuted"),
        ];

        // outer t=2.0 -> local 1.0 + offset 1.5 = 2.5 -> inner 10 + 2.5 = 12.5 (inside innerActive [12, 13))
        IReadOnlyList<string> hit = UnloadedObjectDiagnostics.CollectForTime(
            outer,
            MediaTime.FromSeconds(2.0),
            packages
        );
        // outer t=1.2 -> local 0.2 + offset 1.5 = 1.7 -> inner 11.7 (before innerActive)
        IReadOnlyList<string> miss = UnloadedObjectDiagnostics.CollectForTime(
            outer,
            MediaTime.FromSeconds(1.2),
            packages
        );
        IReadOnlyList<string> board = UnloadedObjectDiagnostics.CollectForTimes(
            outer,
            [MediaTime.FromSeconds(1.2), MediaTime.FromSeconds(2.0), MediaTime.FromSeconds(2.2)],
            packages
        );
        IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(outer, packages);

        embed.IsEnabled.Value = false;
        IReadOnlyList<string> disabled = UnloadedObjectDiagnostics.CollectForTime(
            outer,
            MediaTime.FromSeconds(2.0),
            packages
        );

        Assert.Multiple(() =>
        {
            Assert.That(hit, Has.Count.EqualTo(1));
            Assert.That(hit[0], Does.Contain("Test.Inner 1.0.0 (1 object(s);"));
            Assert.That(hit[0], Does.Not.Contain("Test.InnerMuted"));
            Assert.That(miss, Is.Empty);
            Assert.That(board, Has.Count.EqualTo(1));
            Assert.That(board[0], Does.Contain("Test.Inner 1.0.0 (1 object(s);"));
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.Inner 1.0.0 (1 object(s);"));
            Assert.That(disabled, Is.Empty);
        });
    }

    [Test]
    public void Embedded_scene_sound_reports_audio_fallbacks_for_export_with_offset_and_speed()
    {
        string dir = TestWorkspace.CreateDirectory();
        var outer = new Scene(160, 90, "outer")
        {
            Uri = new Uri(Path.Combine(dir, "Outer.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        var inner = new Scene(160, 90, "inner")
        {
            Uri = new Uri(Path.Combine(dir, "Inner.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element innerSoundElement = AddElement(inner, 3, 1);
        innerSoundElement.AddObject(CreateFallbackSound("[Missing.InnerAudio]InnerAudio:Thing"));

        var embed = new SceneSound
        {
            ReferencedScene = { Value = inner },
            OffsetPosition = { Value = MediaTime.FromSeconds(0.5) },
            Speed = { Value = 200f },
        };
        Element outerElement = AddElement(outer, 0, 2);
        outerElement.AddObject(embed);
        InstalledExtensionPackage[] packages = [Package("Test.InnerAudio", "Missing.InnerAudio")];

        // outer [0, 2) at 200% speed + 0.5s offset -> inner [0.5, 4.5) clamped to [0, 4), hits [3, 4).
        IReadOnlyList<string> still = UnloadedObjectDiagnostics.CollectForTime(
            outer,
            MediaTime.FromSeconds(1.5),
            packages
        );
        IReadOnlyList<string> exportHit = UnloadedObjectDiagnostics.CollectForWindow(outer, packages);

        embed.Speed.Value = 100f;
        // outer [0, 2) at 100% speed + 0.5s offset -> inner [0.5, 2.5), misses [3, 4).
        IReadOnlyList<string> exportMiss = UnloadedObjectDiagnostics.CollectForWindow(outer, packages);

        Assert.Multiple(() =>
        {
            Assert.That(still, Is.Empty);
            Assert.That(exportHit, Has.Count.EqualTo(1));
            Assert.That(exportHit[0], Does.Contain("Test.InnerAudio 1.0.0 (1 object(s);"));
            Assert.That(exportMiss, Is.Empty);
        });
    }

    [Test]
    public void Cyclic_embedded_scenes_terminate_and_report_unloaded_objects_once()
    {
        string dir = TestWorkspace.CreateDirectory();
        var sceneA = new Scene(160, 90, "A")
        {
            Uri = new Uri(Path.Combine(dir, "A.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        var sceneB = new Scene(160, 90, "B")
        {
            Uri = new Uri(Path.Combine(dir, "B.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element selfEmbed = AddElement(sceneA, 0, 4);
        selfEmbed.AddObject(new SceneDrawable { ReferencedScene = { Value = sceneA } });
        Element toB = AddElement(sceneA, 0, 4);
        toB.AddObject(new SceneDrawable { ReferencedScene = { Value = sceneB } });
        Element backToA = AddElement(sceneB, 0, 4);
        backToA.AddObject(new SceneDrawable { ReferencedScene = { Value = sceneA } });
        backToA.AddObject(CreateFallback("[Missing.CycleB]CycleB:Thing"));
        InstalledExtensionPackage[] packages = [Package("Test.CycleB", "Missing.CycleB")];

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForTime(
            sceneA,
            MediaTime.FromSeconds(1),
            packages
        );

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 1 object(s) Beutl could not load:"));
            Assert.That(warnings[0], Does.Contain("Test.CycleB 1.0.0 (1 object(s);"));
        });
    }

    [Test]
    public void Deep_branching_embedded_scene_chain_captures_and_queries_without_exponential_growth()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scenes = new Scene[20];
        for (int i = 0; i < scenes.Length; i++)
        {
            scenes[i] = new Scene(160, 90, $"scene-{i}")
            {
                Uri = new Uri(Path.Combine(dir, $"Scene{i}.scene")),
                Duration = { Value = MediaTime.FromSeconds(4) },
            };
        }

        for (int i = 0; i < scenes.Length - 1; i++)
        {
            Element first = AddElement(scenes[i], 0, 1);
            first.AddObject(new SceneDrawable { ReferencedScene = { Value = scenes[i + 1] } });
            Element second = AddElement(scenes[i], 1, 1);
            second.AddObject(new SceneDrawable { ReferencedScene = { Value = scenes[i + 1] } });
        }

        Element leaf = AddElement(scenes[^1], 0, 1);
        leaf.AddObject(CreateFallback("[Missing.Deep]Deep:Thing"));
        InstalledExtensionPackage[] packages = [Package("Test.Deep", "Missing.Deep")];

        UnloadedObjectSceneCapture capture = UnloadedObjectDiagnostics.Capture(scenes[0]);
        IReadOnlyList<string> firstShot = capture.ForTime(MediaTime.FromSeconds(0.5), packages);
        IReadOnlyList<string> board = capture.ForTimes(
            [MediaTime.FromSeconds(0.5), MediaTime.FromSeconds(1.5)],
            packages
        );
        IReadOnlyList<string> export = capture.ForWindow(packages);
        IReadOnlyList<string> miss = capture.ForTime(MediaTime.FromSeconds(2.5), packages);

        Assert.Multiple(() =>
        {
            Assert.That(firstShot, Has.Count.EqualTo(1));
            Assert.That(firstShot[0], Does.Contain("Test.Deep 1.0.0 (1 object(s);"));
            Assert.That(board, Has.Count.EqualTo(1));
            Assert.That(board[0], Does.Contain("Test.Deep 1.0.0 (1 object(s);"));
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.Deep 1.0.0 (1 object(s);"));
            Assert.That(miss, Is.Empty);
        });
    }

    [Test]
    public void Deep_distinct_scene_chain_captures_without_stack_overflow()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scenes = new Scene[500];
        for (int i = 0; i < scenes.Length; i++)
        {
            scenes[i] = new Scene(160, 90, $"chain-{i}")
            {
                Uri = new Uri(Path.Combine(dir, $"Chain{i}.scene")),
                Duration = { Value = MediaTime.FromSeconds(4) },
            };
        }

        for (int i = 0; i < scenes.Length - 1; i++)
        {
            Element el = AddElement(scenes[i], 0, 4);
            el.AddObject(new SceneDrawable { ReferencedScene = { Value = scenes[i + 1] } });
        }

        Element reachable = AddElement(scenes[10], 0, 4);
        reachable.AddObject(CreateFallback("[Missing.Reachable]Reachable:Thing"));
        Element deep = AddElement(scenes[^1], 0, 4);
        deep.AddObject(CreateFallback("[Missing.TooDeep]TooDeep:Thing"));
        InstalledExtensionPackage[] packages =
        [
            Package("Test.Reachable", "Missing.Reachable"),
            Package("Test.TooDeep", "Missing.TooDeep"),
        ];

        UnloadedObjectSceneCapture capture = UnloadedObjectDiagnostics.Capture(scenes[0]);
        IReadOnlyList<string> atTime = capture.ForTime(MediaTime.FromSeconds(1), packages);
        IReadOnlyList<string> window = capture.ForWindow(packages);

        Assert.Multiple(() =>
        {
            Assert.That(atTime, Has.Count.EqualTo(1));
            Assert.That(atTime[0], Does.Contain("Test.Reachable 1.0.0 (1 object(s);"));
            Assert.That(atTime[0], Does.Not.Contain("Test.TooDeep"));
            Assert.That(window, Has.Count.EqualTo(1));
            Assert.That(window[0], Does.Contain("Test.Reachable 1.0.0 (1 object(s);"));
            Assert.That(window[0], Does.Not.Contain("Test.TooDeep"));
        });
    }

    [Test]
    public void Shared_scene_visited_deeply_first_still_reports_nested_fallback_from_shallow_reference()
    {
        string dir = TestWorkspace.CreateDirectory();
        var root = new Scene(160, 90, "root")
        {
            Uri = new Uri(Path.Combine(dir, "Root.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        var chain = new Scene[30];
        for (int i = 0; i < chain.Length; i++)
        {
            chain[i] = new Scene(160, 90, $"mid-{i}")
            {
                Uri = new Uri(Path.Combine(dir, $"Mid{i}.scene")),
                Duration = { Value = MediaTime.FromSeconds(4) },
            };
        }

        var shared = new Scene(160, 90, "shared")
        {
            Uri = new Uri(Path.Combine(dir, "Shared.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        var leaf = new Scene(160, 90, "leaf")
        {
            Uri = new Uri(Path.Combine(dir, "Leaf.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };

        Element toChain = AddElement(root, 0, 4);
        toChain.AddObject(new SceneDrawable { ReferencedScene = { Value = chain[0] } });
        for (int i = 0; i < chain.Length - 1; i++)
        {
            Element step = AddElement(chain[i], 0, 4);
            step.AddObject(new SceneDrawable { ReferencedScene = { Value = chain[i + 1] } });
        }

        Element chainToShared = AddElement(chain[^1], 0, 4);
        chainToShared.AddObject(new SceneDrawable { ReferencedScene = { Value = shared } });

        Element directToShared = AddElement(root, 0, 4);
        directToShared.AddObject(new SceneDrawable { ReferencedScene = { Value = shared } });

        Element sharedToLeaf = AddElement(shared, 0, 4);
        sharedToLeaf.AddObject(new SceneDrawable { ReferencedScene = { Value = leaf } });

        Element leafFallback = AddElement(leaf, 0, 4);
        leafFallback.AddObject(CreateFallback("[Missing.Shallow]Shallow:Thing"));
        InstalledExtensionPackage[] packages = [Package("Test.Shallow", "Missing.Shallow")];

        UnloadedObjectSceneCapture capture = UnloadedObjectDiagnostics.Capture(root);
        IReadOnlyList<string> atTime = capture.ForTime(MediaTime.FromSeconds(1), packages);
        IReadOnlyList<string> atTimes = capture.ForTimes([MediaTime.FromSeconds(1)], packages);
        IReadOnlyList<string> window = capture.ForWindow(packages);

        Assert.Multiple(() =>
        {
            Assert.That(atTime, Has.Count.EqualTo(1));
            Assert.That(atTime[0], Does.Contain("Test.Shallow 1.0.0 (1 object(s);"));
            Assert.That(atTimes, Has.Count.EqualTo(1));
            Assert.That(atTimes[0], Does.Contain("Test.Shallow 1.0.0 (1 object(s);"));
            Assert.That(window, Has.Count.EqualTo(1));
            Assert.That(window[0], Does.Contain("Test.Shallow 1.0.0 (1 object(s);"));
        });
    }

    [Test]
    public void Disabled_engine_object_and_its_fallback_children_are_skipped()
    {
        Scene scene = CreateScene(out Element element);
        var disabledShape = new RectShape
        {
            IsEnabled = { Value = false },
            FilterEffect =
            {
                Value = new FallbackFilterEffect
                {
                    Json = new JsonObject { ["$type"] = "[Missing.Disabled]Disabled:Effect" },
                    Reason = FallbackReason.TypeNotFound,
                },
            },
        };
        FallbackDrawable disabledFallback = CreateFallback("[Missing.Disabled]Disabled:Drawable");
        disabledFallback.IsEnabled.Value = false;
        element.AddObject(disabledShape);
        element.AddObject(disabledFallback);
        InstalledExtensionPackage[] packages = [Package("Test.Disabled", "Missing.Disabled")];

        Assert.Multiple(() =>
        {
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(0.5), packages),
                Is.Empty
            );
            Assert.That(UnloadedObjectDiagnostics.CollectForWindow(scene, packages), Is.Empty);
        });
    }

    [Test]
    public void Transition_held_incoming_and_outgoing_elements_are_included_in_render_scope()
    {
        var scene = new Scene(160, 90, "transitions")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "Transitions.scene")),
            Duration = { Value = MediaTime.FromSeconds(2) },
        };
        Element outgoing = AddElement(scene, 0, 2);
        outgoing.ZIndex.Value = 0;
        outgoing.ExitTransition.Value = new FadeTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        Element incoming = AddElement(scene, 2, 2);
        incoming.ZIndex.Value = 0;
        incoming.AddObject(CreateFallback("[Missing.Incoming]Incoming:Thing"));
        InstalledExtensionPackage[] packages =
        [
            Package("Test.Incoming", "Missing.Incoming"),
            Package("Test.Outgoing", "Missing.Outgoing"),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(0.5), packages),
                Is.Empty
            );
            IReadOnlyList<string> duringExit = UnloadedObjectDiagnostics.CollectForTime(
                scene,
                MediaTime.FromSeconds(1.5),
                packages
            );
            Assert.That(duringExit, Has.Count.EqualTo(1));
            Assert.That(duringExit[0], Does.Contain("Test.Incoming 1.0.0 (1 object(s);"));
            IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.Incoming 1.0.0 (1 object(s);"));
        });

        var enterScene = new Scene(160, 90, "enter-transitions")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "EnterTransitions.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element prev = AddElement(enterScene, 0, 2);
        prev.ZIndex.Value = 0;
        prev.AddObject(CreateFallback("[Missing.Outgoing]Outgoing:Thing"));
        Element next = AddElement(enterScene, 2, 2);
        next.ZIndex.Value = 0;
        next.EnterTransition.Value = new FadeTransition { Duration = { Value = MediaTime.FromSeconds(1) } };

        Assert.Multiple(() =>
        {
            IReadOnlyList<string> duringEnter = UnloadedObjectDiagnostics.CollectForTime(
                enterScene,
                MediaTime.FromSeconds(2.5),
                packages
            );
            Assert.That(duringEnter, Has.Count.EqualTo(1));
            Assert.That(duringEnter[0], Does.Contain("Test.Outgoing 1.0.0 (1 object(s);"));
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(enterScene, MediaTime.FromSeconds(3.5), packages),
                Is.Empty
            );
        });
    }

    [Test]
    public void Output_hidden_element_skips_graphics_unless_used_as_track_matte_while_keeping_audio()
    {
        var scene = new Scene(160, 90, "visibility")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "Visibility.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element hidden = AddElement(scene, 0, 4);
        hidden.ZIndex.Value = 0;
        hidden.IsVisibleInOutput.Value = false;
        hidden.AddObject(CreateFallback("[Missing.HiddenGfx]Hidden:Drawable"));
        hidden.AddObject(CreateFallbackSound("[Missing.HiddenAud]Hidden:Sound"));
        InstalledExtensionPackage[] packages =
        [
            Package("Test.HiddenGfx", "Missing.HiddenGfx"),
            Package("Test.HiddenAud", "Missing.HiddenAud"),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(1), packages), Is.Empty);
            IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.HiddenAud 1.0.0 (1 object(s);"));
            Assert.That(export[0], Does.Not.Contain("Test.HiddenGfx"));
        });

        Element consumer = AddElement(scene, 0, 4);
        consumer.ZIndex.Value = 1;
        consumer.MatteMode.Value = MatteMode.Alpha;
        consumer.MatteSourceKind.Value = MatteSourceKind.Layer;
        consumer.MatteSourceZIndex.Value = 0;

        IReadOnlyList<string> withMatte = UnloadedObjectDiagnostics.CollectForTime(
            scene,
            MediaTime.FromSeconds(1),
            packages
        );
        Assert.Multiple(() =>
        {
            Assert.That(withMatte, Has.Count.EqualTo(1));
            Assert.That(withMatte[0], Does.Contain("Test.HiddenGfx 1.0.0 (1 object(s);"));
        });
    }

    [Test]
    public void Outgoing_transition_clamps_in_range_tail_to_last_frame_for_embedded_scene()
    {
        string dir = TestWorkspace.CreateDirectory();
        var child = new Scene(160, 90, "child-hold")
        {
            Uri = new Uri(Path.Combine(dir, "ChildHold.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element childEl = AddElement(child, 1.96, 0.01);
        childEl.AddObject(CreateFallback("[Missing.TailHold]TailHold:Thing"));

        var scene = new Scene(160, 90, "root-hold")
        {
            Uri = new Uri(Path.Combine(dir, "RootHold.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element outgoing = AddElement(scene, 0, 2);
        outgoing.ZIndex.Value = 0;
        outgoing.ExitTransition.Value = new FadeTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        outgoing.AddObject(new SceneDrawable { ReferencedScene = { Value = child } });
        Element incoming = AddElement(scene, 2, 2);
        incoming.ZIndex.Value = 0;
        InstalledExtensionPackage[] packages = [Package("Test.TailHold", "Missing.TailHold")];

        Assert.Multiple(() =>
        {
            IReadOnlyList<string> held = UnloadedObjectDiagnostics.CollectForTime(
                scene,
                MediaTime.FromSeconds(1.99),
                packages
            );
            Assert.That(held, Has.Count.EqualTo(1));
            Assert.That(held[0], Does.Contain("Test.TailHold 1.0.0 (1 object(s);"));
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(0.5), packages),
                Is.Empty
            );
        });
    }

    [Test]
    public void Extreme_embedded_scene_sound_speed_clamps_without_overflow_in_window_query()
    {
        string dir = TestWorkspace.CreateDirectory();
        var child = new Scene(160, 90, "child-speed")
        {
            Uri = new Uri(Path.Combine(dir, "ChildSpeed.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element childEl = AddElement(child, 0, 4);
        childEl.AddObject(CreateFallbackSound("[Missing.FastAudio]FastAudio:Sound"));

        var scene = new Scene(160, 90, "root-speed")
        {
            Uri = new Uri(Path.Combine(dir, "RootSpeed.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element el = AddElement(scene, 0, 1);
        el.AddObject(new SceneSound { ReferencedScene = { Value = child }, Speed = { Value = 1e13f } });
        InstalledExtensionPackage[] packages = [Package("Test.FastAudio", "Missing.FastAudio")];

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);
        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.Contain("Test.FastAudio 1.0.0 (1 object(s);"));
        });
    }

    [Test]
    public void Track_matte_above_resolves_only_nearest_active_layer_and_does_not_bypass_solo_on_farther_layers()
    {
        var scene = new Scene(160, 90, "matte-nearest")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "MatteNearest.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsSolo = { Value = true } });

        Element consumer = AddElement(scene, 0, 4);
        consumer.ZIndex.Value = 2;
        consumer.MatteMode.Value = MatteMode.Alpha;
        consumer.MatteSourceKind.Value = MatteSourceKind.Above;

        Element middle = AddElement(scene, 0, 4);
        middle.ZIndex.Value = 1;
        middle.AddObject(new RectShape());

        Element farther = AddElement(scene, 0, 4);
        farther.ZIndex.Value = 0;
        farther.AddObject(CreateFallback("[Missing.Farther]Farther:Drawable"));
        InstalledExtensionPackage[] packages = [Package("Test.Farther", "Missing.Farther")];

        Assert.Multiple(() =>
        {
            Assert.That(UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(1), packages), Is.Empty);
            Assert.That(UnloadedObjectDiagnostics.CollectForWindow(scene, packages), Is.Empty);
        });

        middle.Length.Value = MediaTime.FromSeconds(2);
        Assert.Multiple(() =>
        {
            Assert.That(UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(1), packages), Is.Empty);
            IReadOnlyList<string> unshadowed = UnloadedObjectDiagnostics.CollectForTime(
                scene,
                MediaTime.FromSeconds(3),
                packages
            );
            Assert.That(unshadowed, Has.Count.EqualTo(1));
            Assert.That(unshadowed[0], Does.Contain("Test.Farther 1.0.0 (1 object(s);"));
            IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.Farther 1.0.0 (1 object(s);"));
        });
    }

    [Test]
    public void Hidden_track_matte_source_only_reports_graphics_when_consumer_is_active_at_that_time()
    {
        var scene = new Scene(160, 90, "matte-timing")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "MatteTiming.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };

        Element hiddenSource = AddElement(scene, 0, 1);
        hiddenSource.ZIndex.Value = 0;
        hiddenSource.IsVisibleInOutput.Value = false;
        hiddenSource.AddObject(CreateFallback("[Missing.TimedMatte]TimedMatte:Drawable"));

        Element consumer = AddElement(scene, 2, 1);
        consumer.ZIndex.Value = 1;
        consumer.MatteMode.Value = MatteMode.Alpha;
        consumer.MatteSourceKind.Value = MatteSourceKind.Layer;
        consumer.MatteSourceZIndex.Value = 0;
        InstalledExtensionPackage[] packages = [Package("Test.TimedMatte", "Missing.TimedMatte")];

        Assert.Multiple(() =>
        {
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(0.5), packages),
                Is.Empty
            );
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(2.5), packages),
                Is.Empty
            );
            Assert.That(UnloadedObjectDiagnostics.CollectForWindow(scene, packages), Is.Empty);
        });

        consumer.Start.Value = MediaTime.FromSeconds(0.5);
        consumer.Length.Value = MediaTime.FromSeconds(2.5);
        Assert.Multiple(() =>
        {
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(0.25), packages),
                Is.Empty
            );
            IReadOnlyList<string> overlap = UnloadedObjectDiagnostics.CollectForTime(
                scene,
                MediaTime.FromSeconds(0.75),
                packages
            );
            Assert.That(overlap, Has.Count.EqualTo(1));
            Assert.That(overlap[0], Does.Contain("Test.TimedMatte 1.0.0 (1 object(s);"));
            IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.TimedMatte 1.0.0 (1 object(s);"));
        });
    }

    [Test]
    public void Healthy_scene_with_track_matte_skips_building_matte_graph()
    {
        var scene = new Scene(160, 90, "healthy-matte")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "HealthyMatte.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element source = AddElement(scene, 0, 4);
        source.ZIndex.Value = 0;
        source.AddObject(new RectShape());

        Element consumer = AddElement(scene, 0, 4);
        consumer.ZIndex.Value = 1;
        consumer.MatteMode.Value = MatteMode.Alpha;
        consumer.MatteSourceKind.Value = MatteSourceKind.Above;

        Assert.That(UnloadedObjectDiagnostics.Capture(scene).MatteGraph, Is.Null);
    }

    [Test]
    public void Sequential_clips_with_long_track_matte_resolve_windows_across_many_intervals()
    {
        var scene = new Scene(160, 90, "sweep-matte")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "SweepMatte.scene")),
            Duration = { Value = MediaTime.FromSeconds(2000) },
        };
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsSolo = { Value = true } });

        for (int i = 0; i < 2000; i++)
        {
            if (i == 1000)
            {
                continue;
            }

            Element clip = AddElement(scene, i, 1);
            clip.ZIndex.Value = 1;
            clip.AddObject(new RectShape());
        }

        Element consumer = AddElement(scene, 0, 2000);
        consumer.ZIndex.Value = 2;
        consumer.MatteMode.Value = MatteMode.Alpha;
        consumer.MatteSourceKind.Value = MatteSourceKind.Above;

        Element shadowed = AddElement(scene, 0, 1000);
        shadowed.ZIndex.Value = 0;
        shadowed.AddObject(CreateFallback("[Missing.Shadowed]Shadowed:Drawable"));

        Element gap = AddElement(scene, 1000, 1);
        gap.ZIndex.Value = 0;
        gap.AddObject(CreateFallback("[Missing.Gap]Gap:Drawable"));

        InstalledExtensionPackage[] packages =
        [
            Package("Test.Shadowed", "Missing.Shadowed"),
            Package("Test.Gap", "Missing.Gap"),
        ];

        IReadOnlyList<string> warnings = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);
        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.Contain("Test.Gap 1.0.0 (1 object(s);"));
            Assert.That(warnings[0], Does.Not.Contain("Test.Shadowed"));
        });
    }

    [Test]
    public void Track_matte_below_resolves_nearest_active_layer_and_handles_missing_target()
    {
        var scene = new Scene(160, 90, "matte-below")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "MatteBelow.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsSolo = { Value = true } });
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 5 }, IsSolo = { Value = true } });

        Element consumer = AddElement(scene, 0, 4);
        consumer.ZIndex.Value = 0;
        consumer.MatteMode.Value = MatteMode.Alpha;
        consumer.MatteSourceKind.Value = MatteSourceKind.Below;

        Element bottomConsumer = AddElement(scene, 0, 4);
        bottomConsumer.ZIndex.Value = 5;
        bottomConsumer.MatteMode.Value = MatteMode.Alpha;
        bottomConsumer.MatteSourceKind.Value = MatteSourceKind.Below;

        Element middle = AddElement(scene, 0, 2);
        middle.ZIndex.Value = 1;
        middle.AddObject(new RectShape());

        Element farther = AddElement(scene, 0, 4);
        farther.ZIndex.Value = 2;
        farther.AddObject(CreateFallback("[Missing.BelowFar]BelowFar:Drawable"));
        InstalledExtensionPackage[] packages = [Package("Test.BelowFar", "Missing.BelowFar")];

        Assert.Multiple(() =>
        {
            Assert.That(UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(1), packages), Is.Empty);
            IReadOnlyList<string> unshadowed = UnloadedObjectDiagnostics.CollectForTime(
                scene,
                MediaTime.FromSeconds(3),
                packages
            );
            Assert.That(unshadowed, Has.Count.EqualTo(1));
            Assert.That(unshadowed[0], Does.Contain("Test.BelowFar 1.0.0 (1 object(s);"));
            IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.BelowFar 1.0.0 (1 object(s);"));
        });
    }

    [Test]
    public void Chained_and_cyclic_track_mattes_resolve_transitive_hidden_sources_without_looping()
    {
        var scene = new Scene(160, 90, "matte-chain")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "MatteChain.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };

        Element root = AddElement(scene, 0, 4);
        root.ZIndex.Value = 2;
        root.MatteMode.Value = MatteMode.Alpha;
        root.MatteSourceKind.Value = MatteSourceKind.Above;

        Element mid = AddElement(scene, 0, 4);
        mid.ZIndex.Value = 1;
        mid.IsVisibleInOutput.Value = false;
        mid.MatteMode.Value = MatteMode.Alpha;
        mid.MatteSourceKind.Value = MatteSourceKind.Above;
        mid.AddObject(CreateFallback("[Missing.ChainMid]ChainMid:Drawable"));

        Element leaf = AddElement(scene, 0, 4);
        leaf.ZIndex.Value = 0;
        leaf.IsVisibleInOutput.Value = false;
        leaf.MatteMode.Value = MatteMode.Alpha;
        leaf.MatteSourceKind.Value = MatteSourceKind.Layer;
        leaf.MatteSourceZIndex.Value = 2;
        leaf.AddObject(CreateFallback("[Missing.ChainLeaf]ChainLeaf:Drawable"));

        InstalledExtensionPackage[] packages =
        [
            Package("Test.ChainMid", "Missing.ChainMid"),
            Package("Test.ChainLeaf", "Missing.ChainLeaf"),
        ];

        Assert.Multiple(() =>
        {
            IReadOnlyList<string> frame = UnloadedObjectDiagnostics.CollectForTime(
                scene,
                MediaTime.FromSeconds(1),
                packages
            );
            Assert.That(frame, Has.Count.EqualTo(1));
            Assert.That(frame[0], Does.Contain("Test.ChainMid"));
            Assert.That(frame[0], Does.Contain("Test.ChainLeaf"));

            IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.ChainMid"));
            Assert.That(export[0], Does.Contain("Test.ChainLeaf"));
        });
    }

    [Test]
    public void Track_matte_transition_holds_and_overlapping_clips_extend_active_matte_windows()
    {
        var endScene = new Scene(160, 90, "matte-end-transition")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "MatteEndTransition.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element outgoing = AddElement(endScene, 0, 2);
        outgoing.ZIndex.Value = 1;
        outgoing.MatteMode.Value = MatteMode.Alpha;
        outgoing.MatteSourceKind.Value = MatteSourceKind.Layer;
        outgoing.MatteSourceZIndex.Value = 0;

        Element next = AddElement(endScene, 2, 2);
        next.ZIndex.Value = 1;
        next.EnterTransition.Value = new FadeTransition { Duration = { Value = MediaTime.FromSeconds(1) } };

        Element other = AddElement(endScene, 0, 4);
        other.ZIndex.Value = 0;
        other.IsVisibleInOutput.Value = false;
        other.AddObject(new RectShape());

        Element heldSource = AddElement(endScene, 2.2, 0.6);
        heldSource.ZIndex.Value = 0;
        heldSource.IsVisibleInOutput.Value = false;
        heldSource.AddObject(CreateFallback("[Missing.EndMatte]EndMatte:Drawable"));

        InstalledExtensionPackage[] endPackages = [Package("Test.EndMatte", "Missing.EndMatte")];
        Assert.Multiple(() =>
        {
            IReadOnlyList<string> duringHold = UnloadedObjectDiagnostics.CollectForTime(
                endScene,
                MediaTime.FromSeconds(2.5),
                endPackages
            );
            Assert.That(duringHold, Has.Count.EqualTo(1));
            Assert.That(duringHold[0], Does.Contain("Test.EndMatte"));
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(endScene, MediaTime.FromSeconds(3.5), endPackages),
                Is.Empty
            );
            IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(endScene, endPackages);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.EndMatte"));
        });

        var startScene = new Scene(160, 90, "matte-start-transition")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "MatteStartTransition.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element prev = AddElement(startScene, 0, 2);
        prev.ZIndex.Value = 1;
        prev.ExitTransition.Value = new FadeTransition { Duration = { Value = MediaTime.FromSeconds(1) } };

        Element incoming = AddElement(startScene, 2, 2);
        incoming.ZIndex.Value = 1;
        incoming.MatteMode.Value = MatteMode.Alpha;
        incoming.MatteSourceKind.Value = MatteSourceKind.Layer;
        incoming.MatteSourceZIndex.Value = 0;

        Element startSource = AddElement(startScene, 1.2, 0.6);
        startSource.ZIndex.Value = 0;
        startSource.IsVisibleInOutput.Value = false;
        startSource.AddObject(CreateFallback("[Missing.StartMatte]StartMatte:Drawable"));

        InstalledExtensionPackage[] startPackages = [Package("Test.StartMatte", "Missing.StartMatte")];
        Assert.Multiple(() =>
        {
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(startScene, MediaTime.FromSeconds(0.5), startPackages),
                Is.Empty
            );
            IReadOnlyList<string> duringHold = UnloadedObjectDiagnostics.CollectForTime(
                startScene,
                MediaTime.FromSeconds(1.5),
                startPackages
            );
            Assert.That(duringHold, Has.Count.EqualTo(1));
            Assert.That(duringHold[0], Does.Contain("Test.StartMatte"));
            IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(startScene, startPackages);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.StartMatte"));
        });
    }

    [Test]
    public void Hidden_element_own_transition_warning_follows_a_boundary_with_a_visible_side()
    {
        var scene = new Scene(160, 90, "hidden-enter-transition")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "HiddenEnterTransition.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element visible = AddElement(scene, 0, 2);
        visible.ZIndex.Value = 0;
        Element hidden = AddElement(scene, 2, 2);
        hidden.ZIndex.Value = 0;
        hidden.IsVisibleInOutput.Value = false;
        hidden.AddObject(CreateFallback("[Missing.HiddenGfx]Hidden:Drawable"));
        var enter = new FallbackClipTransition
        {
            Json = new JsonObject { ["$type"] = "[Missing.EnterTransition]Missing:Transition" },
        };
        enter.Duration.Value = MediaTime.FromSeconds(1);
        hidden.EnterTransition.Value = enter;
        InstalledExtensionPackage[] packages =
        [
            Package("Test.EnterTransition", "Missing.EnterTransition"),
            Package("Test.HiddenGfx", "Missing.HiddenGfx"),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(0.5), packages),
                Is.Empty
            );
            IReadOnlyList<string> during = UnloadedObjectDiagnostics.CollectForTime(
                scene,
                MediaTime.FromSeconds(2.5),
                packages
            );
            Assert.That(during, Has.Count.EqualTo(1));
            Assert.That(during[0], Does.Contain("Test.EnterTransition 1.0.0 (1 object(s);"));
            Assert.That(during[0], Does.Not.Contain("Test.HiddenGfx"));
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(scene, MediaTime.FromSeconds(3.5), packages),
                Is.Empty
            );
            IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.EnterTransition 1.0.0 (1 object(s);"));
            Assert.That(export[0], Does.Not.Contain("Test.HiddenGfx"));
        });

        var exitScene = new Scene(160, 90, "hidden-exit-transition")
        {
            Uri = new Uri(Path.Combine(TestWorkspace.CreateDirectory(), "HiddenExitTransition.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element hiddenOutgoing = AddElement(exitScene, 0, 2);
        hiddenOutgoing.ZIndex.Value = 0;
        hiddenOutgoing.IsVisibleInOutput.Value = false;
        hiddenOutgoing.AddObject(CreateFallback("[Missing.HiddenOutGfx]HiddenOut:Drawable"));
        var exit = new FallbackClipTransition
        {
            Json = new JsonObject { ["$type"] = "[Missing.ExitTransition]Missing:Transition" },
        };
        exit.Duration.Value = MediaTime.FromSeconds(1);
        hiddenOutgoing.ExitTransition.Value = exit;
        Element visibleIncoming = AddElement(exitScene, 2, 2);
        visibleIncoming.ZIndex.Value = 0;
        InstalledExtensionPackage[] exitPackages =
        [
            Package("Test.ExitTransition", "Missing.ExitTransition"),
            Package("Test.HiddenOutGfx", "Missing.HiddenOutGfx"),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(exitScene, MediaTime.FromSeconds(0.5), exitPackages),
                Is.Empty
            );
            IReadOnlyList<string> during = UnloadedObjectDiagnostics.CollectForTime(
                exitScene,
                MediaTime.FromSeconds(1.5),
                exitPackages
            );
            Assert.That(during, Has.Count.EqualTo(1));
            Assert.That(during[0], Does.Contain("Test.ExitTransition 1.0.0 (1 object(s);"));
            Assert.That(during[0], Does.Not.Contain("Test.HiddenOutGfx"));
            Assert.That(
                UnloadedObjectDiagnostics.CollectForTime(exitScene, MediaTime.FromSeconds(2.5), exitPackages),
                Is.Empty
            );
            IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(exitScene, exitPackages);
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.ExitTransition 1.0.0 (1 object(s);"));
            Assert.That(export[0], Does.Not.Contain("Test.HiddenOutGfx"));
        });
    }

    [Test]
    public void Expression_driven_offset_includes_embedded_child_fallbacks_over_the_full_range()
    {
        string dir = TestWorkspace.CreateDirectory();
        var inner = new Scene(160, 90, "inner-expr-offset")
        {
            Uri = new Uri(Path.Combine(dir, "InnerExprOffset.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element innerFallback = AddElement(inner, 3, 1);
        innerFallback.AddObject(CreateFallback("[Missing.StepInner]StepInner:Thing"));

        var outer = new Scene(160, 90, "outer-expr-offset")
        {
            Uri = new Uri(Path.Combine(dir, "OuterExprOffset.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        var embed = new SceneDrawable { ReferencedScene = { Value = inner } };
        embed.OffsetPosition.Expression = new StepOffsetExpression();
        Element outerElement = AddElement(outer, 0, 4);
        outerElement.AddObject(embed);
        InstalledExtensionPackage[] packages = [Package("Test.StepInner", "Missing.StepInner")];

        IReadOnlyList<string> firstSample = UnloadedObjectDiagnostics.CollectForTime(
            outer,
            MediaTime.FromSeconds(1),
            packages
        );
        IReadOnlyList<string> secondSample = UnloadedObjectDiagnostics.CollectForTime(
            outer,
            MediaTime.FromSeconds(2),
            packages
        );
        IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(outer, packages);

        embed.OffsetPosition.Expression = null;
        embed.OffsetPosition.Value = MediaTime.Zero;
        IReadOnlyList<string> constantOffset = UnloadedObjectDiagnostics.CollectForTime(
            outer,
            MediaTime.FromSeconds(2),
            packages
        );

        Assert.Multiple(() =>
        {
            Assert.That(firstSample, Has.Count.EqualTo(1));
            Assert.That(firstSample[0], Does.Contain("Test.StepInner 1.0.0 (1 object(s);"));
            Assert.That(secondSample, Has.Count.EqualTo(1));
            Assert.That(secondSample[0], Does.Contain("Test.StepInner 1.0.0 (1 object(s);"));
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.StepInner 1.0.0 (1 object(s);"));
            Assert.That(constantOffset, Is.Empty);
        });
    }

    [Test]
    public void Export_window_evaluates_a_held_matte_source_at_last_frame_not_over_child_range()
    {
        string dir = TestWorkspace.CreateDirectory();
        var child = new Scene(160, 90, "hold-tail-child")
        {
            Uri = new Uri(Path.Combine(dir, "HoldTailChild.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element childLate = AddElement(child, 1.98, 0.02);
        childLate.AddObject(CreateFallback("[Missing.HoldTail]HoldTail:Thing"));

        var scene = new Scene(160, 90, "hold-tail-root")
        {
            Uri = new Uri(Path.Combine(dir, "HoldTailRoot.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element hiddenSource = AddElement(scene, 0, 2);
        hiddenSource.ZIndex.Value = 0;
        hiddenSource.IsVisibleInOutput.Value = false;
        hiddenSource.ExitTransition.Value = new FadeTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        hiddenSource.AddObject(new SceneDrawable { ReferencedScene = { Value = child } });
        Element following = AddElement(scene, 2, 2);
        following.ZIndex.Value = 0;
        Element consumer = AddElement(scene, 1.98, 0.02);
        consumer.ZIndex.Value = 1;
        consumer.MatteMode.Value = MatteMode.Alpha;
        consumer.MatteSourceKind.Value = MatteSourceKind.Layer;
        consumer.MatteSourceZIndex.Value = 0;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsSolo = { Value = true } });
        InstalledExtensionPackage[] packages = [Package("Test.HoldTail", "Missing.HoldTail")];

        IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);
        childLate.Start.Value = MediaTime.FromSeconds(1.96);
        childLate.Length.Value = MediaTime.FromSeconds(0.01);
        IReadOnlyList<string> atHold = UnloadedObjectDiagnostics.CollectForWindow(scene, packages);

        Assert.Multiple(() =>
        {
            Assert.That(export, Is.Empty);
            Assert.That(atHold, Has.Count.EqualTo(1));
            Assert.That(atHold[0], Does.Contain("Test.HoldTail 1.0.0 (1 object(s);"));
        });
    }

    [Test]
    public void Expression_offset_scans_child_fallbacks_beyond_the_child_duration()
    {
        string dir = TestWorkspace.CreateDirectory();
        var child = new Scene(160, 90, "child-beyond-duration")
        {
            Uri = new Uri(Path.Combine(dir, "ChildBeyondDuration.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element beyond = AddElement(child, 10, 1);
        beyond.AddObject(CreateFallback("[Missing.BeyondDuration]Beyond:Thing"));

        var outer = new Scene(160, 90, "outer-beyond-duration")
        {
            Uri = new Uri(Path.Combine(dir, "OuterBeyondDuration.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        var embed = new SceneDrawable { ReferencedScene = { Value = child } };
        embed.OffsetPosition.Expression = new ConstantOffsetExpression(MediaTime.FromSeconds(10));
        Element outerElement = AddElement(outer, 0, 4);
        outerElement.AddObject(embed);
        InstalledExtensionPackage[] packages = [Package("Test.BeyondDuration", "Missing.BeyondDuration")];

        IReadOnlyList<string> atSample = UnloadedObjectDiagnostics.CollectForTime(
            outer,
            MediaTime.FromSeconds(0.5),
            packages
        );
        IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(outer, packages);

        Assert.Multiple(() =>
        {
            Assert.That(atSample, Has.Count.EqualTo(1));
            Assert.That(atSample[0], Does.Contain("Test.BeyondDuration 1.0.0 (1 object(s);"));
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.BeyondDuration 1.0.0 (1 object(s);"));
        });
    }

    [Test]
    public void Expression_speed_that_starts_at_zero_still_reports_child_audio_fallbacks()
    {
        string dir = TestWorkspace.CreateDirectory();
        var child = new Scene(160, 90, "child-dynamic-speed")
        {
            Uri = new Uri(Path.Combine(dir, "ChildDynamicSpeed.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        Element childAudio = AddElement(child, 1, 2);
        childAudio.AddObject(CreateFallbackSound("[Missing.DynamicSpeed]DynamicSpeed:Sound"));

        var outer = new Scene(160, 90, "outer-dynamic-speed")
        {
            Uri = new Uri(Path.Combine(dir, "OuterDynamicSpeed.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        var sound = new SceneSound { ReferencedScene = { Value = child } };
        sound.Speed.Expression = new StepSpeedExpression();
        Element outerElement = AddElement(outer, 0, 4);
        outerElement.AddObject(sound);
        InstalledExtensionPackage[] packages = [Package("Test.DynamicSpeed", "Missing.DynamicSpeed")];

        IReadOnlyList<string> export = UnloadedObjectDiagnostics.CollectForWindow(outer, packages);
        Assert.Multiple(() =>
        {
            Assert.That(export, Has.Count.EqualTo(1));
            Assert.That(export[0], Does.Contain("Test.DynamicSpeed 1.0.0 (1 object(s);"));
        });
    }

    private sealed class StepOffsetExpression : IExpression<MediaTime>
    {
        public string ExpressionString => "step";

        public bool Validate(out string? error)
        {
            error = null;
            return true;
        }

        public MediaTime Evaluate(ExpressionContext context) =>
            context.Time >= MediaTime.FromSeconds(2) ? MediaTime.FromSeconds(1) : MediaTime.Zero;
    }

    private sealed class ConstantOffsetExpression(MediaTime offset) : IExpression<MediaTime>
    {
        public string ExpressionString => "constant offset";

        public bool Validate(out string? error)
        {
            error = null;
            return true;
        }

        public MediaTime Evaluate(ExpressionContext context) => offset;
    }

    private sealed class StepSpeedExpression : IExpression<float>
    {
        public string ExpressionString => "step speed";

        public bool Validate(out string? error)
        {
            error = null;
            return true;
        }

        public float Evaluate(ExpressionContext context) => context.Time >= MediaTime.FromSeconds(2) ? 100f : 0f;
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
            Uri = new Uri(
                Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"element-{Guid.NewGuid():N}.belm")
            ),
        };
        scene.Children.Add(element);
        return element;
    }

    private static FallbackDrawable CreateFallback(
        string typeName,
        FallbackReason reason = FallbackReason.TypeNotFound,
        string? message = null
    )
    {
        return new FallbackDrawable
        {
            Json = new JsonObject { ["$type"] = typeName },
            Reason = reason,
            ErrorMessage = message,
        };
    }

    private static FallbackSound CreateFallbackSound(
        string typeName,
        FallbackReason reason = FallbackReason.TypeNotFound,
        string? message = null
    )
    {
        return new FallbackSound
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
