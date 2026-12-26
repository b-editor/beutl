using System.Text.Json;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>What an HTML clip tells its page, checked without a browser: the time, the variables and what the clip is made of.</summary>
[TestFixture]
public sealed class HtmlClipResourceTests
{
    private const double ElementStart = 2;

    private BeutlApplication _app = null!;
    private Scene _scene = null!;
    private Element _element = null!;
    private HtmlClip _clip = null!;
    private DecoderRegistry _decoders = null!;
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "beutl-html-clip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "index.html"), "<html></html>");

        _scene = new Scene(64, 48, "Html");
        var project = new Project { Items = { _scene } };
        _app = new BeutlApplication { Projects = { project } };
        _clip = new HtmlClip { Source = { Value = HtmlSource.Open(_folder) } };
        _element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(ElementStart) },
            Length = { Value = MediaTime.FromSeconds(4) },
        };
        _element.AddObject(_clip);
        _scene.Children.Add(_element);

        _decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = new FakeHtmlPageProvider() };
    }

    [TearDown]
    public void TearDown()
    {
        _app.Projects.Clear();
        Directory.Delete(_folder, recursive: true);
    }

    private HtmlClip.Resource Reconcile(
        double sceneSeconds,
        int framesPerSecond = 30,
        DecoderRegistry? decoders = null
    ) =>
        _clip.ToResource(
            new CompositionContext(MediaTime.FromSeconds(sceneSeconds))
            {
                Decoders = decoders ?? _decoders,
                FrameRate = new Rational(framesPerSecond),
            }
        );

    private JsonElement VariablesAt(double sceneSeconds)
    {
        using HtmlClip.Resource resource = Reconcile(sceneSeconds);
        return JsonDocument.Parse(resource.VariablesJson).RootElement.Clone();
    }

    [Test]
    public void A_folder_stands_for_the_index_file_in_it()
    {
        HtmlSource folder = HtmlSource.Open(_folder);
        HtmlSource file = HtmlSource.Open(Path.Combine(_folder, "index.html"));

        using HtmlSource.Resource resource = (HtmlSource.Resource)folder.ToResource(CompositionContext.Default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(folder.Uri, Is.EqualTo(file.Uri));
            Assert.That(resource.Folder, Is.EqualTo(_folder));
            Assert.That(resource.EntryFile, Is.EqualTo("index.html"));
            Assert.That(resource.IsOffline, Is.False);
        }
    }

    [Test]
    public void The_page_is_at_the_time_of_the_element_and_not_at_the_time_of_the_scene()
    {
        using HtmlClip.Resource atStart = Reconcile(ElementStart);
        using HtmlClip.Resource later = Reconcile(ElementStart + 0.5);
        using HtmlClip.Resource before = Reconcile(ElementStart - 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(atStart.PageSeconds, Is.Zero);
            Assert.That(later.PageSeconds, Is.EqualTo(0.5).Within(1e-9));
            Assert.That(before.PageSeconds, Is.Zero, "The page has no time before it starts.");
        }
    }

    [Test]
    public void The_page_is_given_whole_frames_of_the_scene_frame_rate()
    {
        using HtmlClip.Resource thirty = Reconcile(ElementStart + 0.02, 30);
        using HtmlClip.Resource sixty = Reconcile(ElementStart + 0.02, 60);
        using HtmlClip.Resource none = Reconcile(ElementStart + 0.02, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                thirty.PageSeconds,
                Is.EqualTo(1 / 30.0).Within(1e-9),
                "0.02 s is closer to frame 1 than to frame 0."
            );
            Assert.That(sixty.PageSeconds, Is.EqualTo(1 / 60.0).Within(1e-9));
            Assert.That(
                none.PageSeconds,
                Is.EqualTo(1 / 30.0).Within(1e-9),
                "Without a frame rate the clip counts 30 frames a second."
            );
        }
    }

    [Test]
    public void The_resource_changes_when_the_frame_does_and_not_between_frames()
    {
        using HtmlClip.Resource first = Reconcile(ElementStart);
        int version = first.Version;
        bool bumped = false;
        first.Reconcile(
            _clip,
            new CompositionContext(MediaTime.FromSeconds(ElementStart + 0.001))
            {
                Decoders = _decoders,
                FrameRate = new Rational(30),
            },
            ref bumped
        );
        int sameFrame = first.Version;
        first.Reconcile(
            _clip,
            new CompositionContext(MediaTime.FromSeconds(ElementStart + 0.5))
            {
                Decoders = _decoders,
                FrameRate = new Rational(30),
            },
            ref bumped
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sameFrame, Is.EqualTo(version));
            Assert.That(first.Version, Is.GreaterThan(version));
        }
    }

    [Test]
    public void Each_kind_of_variable_is_written_as_the_page_reads_it()
    {
        _clip.Variables.Add(
            new HtmlTextVariable { Name = { Value = "title" }, Value = { Value = "Say \"hi\" <b>&</b>" } }
        );
        _clip.Variables.Add(new HtmlNumberVariable { Name = { Value = "size" }, Value = { Value = 12.5f } });
        _clip.Variables.Add(
            new HtmlColorVariable { Name = { Value = "accent" }, Value = { Value = Color.FromRgb(255, 128, 0) } }
        );
        _clip.Variables.Add(
            new HtmlColorVariable { Name = { Value = "ghost" }, Value = { Value = Color.FromArgb(128, 17, 34, 51) } }
        );
        _clip.Variables.Add(new HtmlBooleanVariable { Name = { Value = "on" }, Value = { Value = true } });

        JsonElement variables = VariablesAt(ElementStart);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(variables.GetProperty("title").GetString(), Is.EqualTo("Say \"hi\" <b>&</b>"));
            Assert.That(variables.GetProperty("size").ValueKind, Is.EqualTo(JsonValueKind.Number));
            Assert.That(variables.GetProperty("size").GetSingle(), Is.EqualTo(12.5f));
            Assert.That(variables.GetProperty("accent").GetString(), Is.EqualTo("#ff8000"));
            Assert.That(variables.GetProperty("ghost").GetString(), Is.EqualTo("#11223380"));
            Assert.That(variables.GetProperty("on").ValueKind, Is.EqualTo(JsonValueKind.True));
            Assert.That(variables.EnumerateObject().Count(), Is.EqualTo(5));
        }
    }

    [Test]
    public void A_clip_without_variables_gives_the_page_an_empty_object()
    {
        using HtmlClip.Resource resource = Reconcile(ElementStart);

        Assert.That(resource.VariablesJson, Is.EqualTo("{}"));
    }

    [Test]
    public void A_variable_without_a_name_or_a_repeated_one_is_passed_over()
    {
        _clip.Variables.Add(new HtmlNumberVariable { Name = { Value = "" }, Value = { Value = 9f } });
        _clip.Variables.Add(new HtmlNumberVariable { Name = { Value = "a" }, Value = { Value = 1f } });
        _clip.Variables.Add(new HtmlNumberVariable { Name = { Value = "a" }, Value = { Value = 2f } });

        JsonElement variables = VariablesAt(ElementStart);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(variables.EnumerateObject().Count(), Is.EqualTo(1));
            Assert.That(variables.GetProperty("a").GetSingle(), Is.EqualTo(1f));
        }
    }

    [Test]
    public void A_number_that_is_not_finite_is_written_as_zero()
    {
        _clip.Variables.Add(new HtmlNumberVariable { Name = { Value = "n" }, Value = { Value = float.NaN } });
        _clip.Variables.Add(
            new HtmlNumberVariable { Name = { Value = "i" }, Value = { Value = float.PositiveInfinity } }
        );

        JsonElement variables = VariablesAt(ElementStart);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(variables.GetProperty("n").GetSingle(), Is.Zero);
            Assert.That(variables.GetProperty("i").GetSingle(), Is.Zero);
        }
    }

    [Test]
    public void A_variable_can_be_keyframed()
    {
        var number = new HtmlNumberVariable { Name = { Value = "speed" } };
        _clip.Variables.Add(number);
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 0f },
                Easing = { Value = new LinearEasing() },
            },
            out _
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1) },
                Value = { Value = 100f },
                Easing = { Value = new LinearEasing() },
            },
            out _
        );
        number.Value.SetKeyFrameAnimation(animation);

        float start = VariablesAt(ElementStart).GetProperty("speed").GetSingle();
        float middle = VariablesAt(ElementStart + 0.5).GetProperty("speed").GetSingle();
        float end = VariablesAt(ElementStart + 1).GetProperty("speed").GetSingle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(start, Is.Zero.Within(0.01f));
            Assert.That(middle, Is.EqualTo(50f).Within(0.5f));
            Assert.That(end, Is.EqualTo(100f).Within(0.01f));
        }
    }

    [Test]
    public void A_variable_can_follow_a_scene_input()
    {
        var holder = new RectShape { Width = { Value = 10 } };
        var input = new SceneInput { Name = { Value = "speed" } };
        input.PropertyNames.Add(nameof(RectShape.Width));
        input.Holder.Value = holder;
        _scene.Inputs.Add(input);
        var number = new HtmlNumberVariable
        {
            Name = { Value = "speed" },
            Value = { Expression = new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Width)) },
        };
        _clip.Variables.Add(number);

        float before = VariablesAt(ElementStart).GetProperty("speed").GetSingle();
        holder.Width.Value = 42;
        float after = VariablesAt(ElementStart).GetProperty("speed").GetSingle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.EqualTo(10f));
            Assert.That(after, Is.EqualTo(42f));
        }
    }

    [Test]
    public void Declared_variables_are_added_with_their_defaults_and_in_their_types()
    {
        var declarations = HtmlVariableDeclaration.Parse([
            """
            [{"id":"title","type":"string","default":"Hello"},{"id":"count","type":"number","default":3},
             {"id":"accent","type":"color","default":"#ff8800"},{"id":"show","type":"boolean","default":true},
             {"id":"mode","type":"choice","default":"b"},{"id":"plain"}]
            """,
        ]);

        bool changed = _clip.SyncVariables(declarations);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.True);
            Assert.That(
                _clip.Variables.Select(v => v.Name.Value),
                Is.EqualTo(new[] { "title", "count", "accent", "show", "mode", "plain" })
            );
            Assert.That(_clip.Variables[0], Is.TypeOf<HtmlTextVariable>());
            Assert.That(((HtmlTextVariable)_clip.Variables[0]).Value.Value, Is.EqualTo("Hello"));
            Assert.That(((HtmlNumberVariable)_clip.Variables[1]).Value.Value, Is.EqualTo(3f));
            Assert.That(((HtmlColorVariable)_clip.Variables[2]).Value.Value, Is.EqualTo(Color.FromRgb(255, 136, 0)));
            Assert.That(((HtmlBooleanVariable)_clip.Variables[3]).Value.Value, Is.True);
            Assert.That(_clip.Variables[4], Is.TypeOf<HtmlTextVariable>(), "A choice is text.");
            Assert.That(((HtmlTextVariable)_clip.Variables[4]).Value.Value, Is.EqualTo("b"));
            Assert.That(((HtmlTextVariable)_clip.Variables[5]).Value.Value, Is.Empty);
        }
    }

    [Test]
    public void A_color_default_is_read_as_a_page_writes_it_with_the_alpha_last()
    {
        var declarations = HtmlVariableDeclaration.Parse([
            """
            [{"id":"a","type":"color","default":"#ff000080"},{"id":"b","type":"color","default":"#f008"},
             {"id":"c","type":"color","default":"#0f0"},{"id":"d","type":"color","default":"#FF8800"},
             {"id":"e","type":"color","default":"not a color"}]
            """,
        ]);

        _clip.SyncVariables(declarations);

        Color At(int index) => ((HtmlColorVariable)_clip.Variables[index]).Value.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                At(0),
                Is.EqualTo(Color.FromArgb(0x80, 255, 0, 0)),
                "#rrggbbaa is half-transparent red, not #aarrggbb"
            );
            Assert.That(At(1), Is.EqualTo(Color.FromArgb(0x88, 255, 0, 0)), "#rgba");
            Assert.That(At(2), Is.EqualTo(Color.FromRgb(0, 255, 0)));
            Assert.That(At(3), Is.EqualTo(Color.FromRgb(255, 136, 0)));
            Assert.That(
                At(4),
                Is.EqualTo(Colors.White),
                "A default that is no color leaves the variable at its own default."
            );
            Assert.That(HtmlColorVariable.ToCssHex(At(0)), Is.EqualTo("#ff000080"), "The page is told what it wrote.");
        }
    }

    [Test]
    public void Syncing_keeps_the_values_that_are_set_and_changes_nothing_when_nothing_is_missing()
    {
        var declarations = HtmlVariableDeclaration.Parse([
            """[{"id":"title","type":"string","default":"Hello"},{"id":"count","type":"number","default":3}]""",
        ]);
        _clip.SyncVariables(declarations);
        ((HtmlTextVariable)_clip.Variables[0]).Value.Value = "Mine";

        bool changed = _clip.SyncVariables(declarations);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.False);
            Assert.That(_clip.Variables, Has.Count.EqualTo(2));
            Assert.That(((HtmlTextVariable)_clip.Variables[0]).Value.Value, Is.EqualTo("Mine"));
        }
    }

    [Test]
    public void Syncing_replaces_a_variable_whose_type_the_page_changed_and_removes_the_undeclared_only_when_asked()
    {
        _clip.Variables.Add(new HtmlTextVariable { Name = { Value = "count" }, Value = { Value = "three" } });
        _clip.Variables.Add(new HtmlTextVariable { Name = { Value = "old" } });
        var declarations = HtmlVariableDeclaration.Parse(["""[{"id":"count","type":"number","default":3}]"""]);

        _clip.SyncVariables(declarations);
        string[] kept = [.. _clip.Variables.Select(v => v.Name.Value)];
        _clip.SyncVariables(declarations, removeUndeclared: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(kept, Is.EquivalentTo(new[] { "old", "count" }));
            Assert.That(_clip.Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "count" }));
            Assert.That(_clip.Variables[0], Is.TypeOf<HtmlNumberVariable>());
            Assert.That(((HtmlNumberVariable)_clip.Variables[0]).Value.Value, Is.EqualTo(3f));
        }
    }

    [Test]
    public void The_length_of_the_page_is_the_original_length_once_it_is_known()
    {
        var provider = (FakeHtmlPageProvider)_decoders.HtmlPages!;
        provider.Duration = 3.25;

        bool beforeDrawing = _clip.TryGetOriginalDuration(out _, _decoders);
        HtmlFrameService
            .For(provider)
            .GetFrame(new HtmlPageRequest(_folder, "index.html", 8, 8), 1, 0, 30, "{}", CancellationToken.None)
            .Release();
        bool afterDrawing = _clip.TryGetOriginalDuration(out MediaTime length, _decoders);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_clip.HasOriginalDuration(), Is.True);
            Assert.That(beforeDrawing, Is.False, "Asking opens no page.");
            Assert.That(afterDrawing, Is.True);
            Assert.That(length.ToSeconds(), Is.EqualTo(3.25).Within(1e-6));
            Assert.That(provider.Opened, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void A_clip_with_its_source_and_variables_survives_saving()
    {
        _clip.Width.Value = 320;
        _clip.Height.Value = 180;
        _clip.Variables.Add(new HtmlTextVariable { Name = { Value = "title" }, Value = { Value = "Hello" } });
        _clip.Variables.Add(new HtmlNumberVariable { Name = { Value = "size" }, Value = { Value = 2.5f } });

        var json = CoreSerializer.SerializeToJsonObject(_clip);
        var loaded = (HtmlClip)CoreSerializer.DeserializeFromJsonObject(json, typeof(HtmlClip));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded.Source.Value, Is.Not.Null);
            Assert.That(loaded.Source.Value!.Uri, Is.EqualTo(_clip.Source.Value!.Uri));
            Assert.That(loaded.Width.Value, Is.EqualTo(320f));
            Assert.That(loaded.Height.Value, Is.EqualTo(180f));
            Assert.That(
                loaded.Variables.Select(v => v.GetType()),
                Is.EqualTo(new[] { typeof(HtmlTextVariable), typeof(HtmlNumberVariable) })
            );
            Assert.That(((HtmlNumberVariable)loaded.Variables[1]).Value.Value, Is.EqualTo(2.5f));
            Assert.That(loaded.Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "title", "size" }));
        }
    }
}
