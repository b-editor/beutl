using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// An element's Start, Length and ZIndex become moves and trims, and its other members become settings.
[TestFixture]
public class ProjectChangeDetectorElementTests
{
    [Test]
    public void Moving_an_element_is_one_move_and_nothing_about_the_copies_of_its_time()
    {
        (Element element, _) = CreateElement();
        element.EnterTransition.Value = new FadeTransition();
        JsonObject before = ToJson(element);
        element.Start.Value = MediaTime.FromSeconds(3);
        JsonObject after = ToJson(element);
        // The object saves a copy of the element's start, which the move changed too.
        Assert.That(
            FirstObject(after)["Start"]!.ToJsonString(),
            Is.Not.EqualTo(FirstObject(before)["Start"]!.ToJsonString())
        );

        IReadOnlyList<ProjectChange> items = DetectItems(before, after);

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.Moved));
            Assert.That(items[0].PropertyName, Is.EqualTo("Start"));
            Assert.That(items[0].ObjectPath, Is.Empty);
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[0].OldValue?.Time, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(items[0].NewValue?.Time, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    [Test]
    public void Moving_an_element_to_another_layer_is_one_move()
    {
        (Element element, _) = CreateElement();
        byte[] before = ToBytes(element);
        element.ZIndex.Value = 3;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.Moved));
            Assert.That(items[0].PropertyName, Is.EqualTo("ZIndex"));
            Assert.That(items[0].OldValue?.Text, Is.EqualTo("1"));
            Assert.That(items[0].NewValue?.Text, Is.EqualTo("3"));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void Shortening_an_element_trims_its_end()
    {
        (Element element, _) = CreateElement();
        byte[] before = ToBytes(element);
        element.Length.Value = MediaTime.FromSeconds(3);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.Trimmed));
            Assert.That(items[0].PropertyName, Is.EqualTo("Length"));
            Assert.That(items[0].OldValue?.Time, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(items[0].NewValue?.Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            // The new end, 2 s + 3 s.
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(5)));
        });
    }

    [Test]
    public void Moving_the_start_while_keeping_the_end_trims_the_start()
    {
        (Element element, _) = CreateElement();
        byte[] before = ToBytes(element);
        element.Start.Value = MediaTime.FromSeconds(3);
        element.Length.Value = MediaTime.FromSeconds(3);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.Trimmed));
            Assert.That(items[0].PropertyName, Is.EqualTo("Start"));
            Assert.That(items[0].OldValue?.Time, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(items[0].NewValue?.Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    [Test]
    public void Moving_and_changing_the_end_is_a_move_and_a_trim_of_the_end()
    {
        (Element element, _) = CreateElement();
        byte[] before = ToBytes(element);
        element.Start.Value = MediaTime.FromSeconds(3);
        element.Length.Value = MediaTime.FromSeconds(2);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(
            items.Select(item => (item.Kind, item.PropertyName)),
            Is.EqualTo(new[] { (ProjectChangeKind.Moved, "Start"), (ProjectChangeKind.Trimmed, "Length") })
        );
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[1].Time, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(items[1].NewValue?.Time, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void Long_values_that_differ_after_the_cut_show_where_they_differ()
    {
        (Element element, _) = CreateElement();
        string opening = new('a', 100);
        element.Name.Value = opening + " alpha";
        byte[] before = ToBytes(element);
        element.Name.Value = opening + " omega";

        ProjectChange name = DetectItems(before, ToBytes(element)).Single(item => item.PropertyName == "Name");

        Assert.Multiple(() =>
        {
            Assert.That(name.OldValue?.Text, Does.Contain("alpha"));
            Assert.That(name.NewValue?.Text, Does.Contain("omega"));
        });
    }

    [Test]
    public void Long_names_in_a_pair_show_where_they_differ()
    {
        string opening = "[Plugin]Some.Long.Namespace:" + new string('N', 80) + "<";

        (ProjectChangeValue oldName, ProjectChangeValue newName) = ChangeValueFormatter.TextPair(
            opening + "Brush>",
            opening + "Color>"
        );

        Assert.Multiple(() =>
        {
            Assert.That(oldName.Text, Does.EndWith("Brush>"));
            Assert.That(newName.Text, Does.EndWith("Color>"));
        });
    }

    [Test]
    public void Other_members_of_the_element_are_settings()
    {
        (Element element, _) = CreateElement();
        byte[] before = ToBytes(element);
        element.Name.Value = "Title";
        element.IsEnabled.Value = false;
        element.AccentColor.Value = Colors.Red;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(
            items.Select(item => (item.Kind, item.PropertyName)),
            Is.EquivalentTo(
                new[]
                {
                    (ProjectChangeKind.ElementSettingChanged, "Name"),
                    (ProjectChangeKind.ElementSettingChanged, "IsEnabled"),
                    (ProjectChangeKind.ElementSettingChanged, "AccentColor"),
                }
            )
        );
        ProjectChange name = items.Single(item => item.PropertyName == "Name");
        ProjectChange enabled = items.Single(item => item.PropertyName == "IsEnabled");
        ProjectChange accent = items.Single(item => item.PropertyName == "AccentColor");
        Assert.Multiple(() =>
        {
            Assert.That(name.OldValue?.Text, Is.EqualTo("Clip"));
            Assert.That(name.NewValue?.Text, Is.EqualTo("Title"));
            Assert.That(name.ObjectPath, Is.Empty);
            Assert.That(enabled.OldValue?.Text, Is.EqualTo(Strings.VersionChange_On));
            Assert.That(enabled.NewValue?.Text, Is.EqualTo(Strings.VersionChange_Off));
            Assert.That(accent.OldValue?.Color, Is.EqualTo(Colors.Teal));
            Assert.That(accent.NewValue?.Color, Is.EqualTo(Colors.Red));
        });
    }

    [Test]
    public void Element_settings_the_change_list_shows_have_display_names()
    {
        var element = new Element();
        var animation = new KeyFrameAnimation<float>();

        Assert.Multiple(() =>
        {
            Assert.That(Property.GetLocalizedName(element.AccentColor), Is.EqualTo(Strings.ElementAccentColor));
            Assert.That(Property.GetLocalizedName(element.IsEnabled), Is.EqualTo(Strings.EnableElement));
            Assert.That(Property.GetLocalizedName(element.MatteSourceKind), Is.EqualTo(Strings.MatteSource));
            Assert.That(Property.GetLocalizedName(element.MatteMode), Is.EqualTo(Strings.TrackMatte));
            Assert.That(Property.GetLocalizedName(element.IsVisibleInOutput), Is.EqualTo(Strings.IsVisibleInOutput));
            Assert.That(Property.GetLocalizedName(element.IsLocked), Is.EqualTo(Strings.Lock));
            Assert.That(Property.GetLocalizedName(animation.UseGlobalClock), Is.EqualTo(Strings.UseGlobalClock));
            // The code names are what the list showed before these members had display names.
            Assert.That(Property.GetLocalizedName(element.AccentColor), Is.Not.EqualTo(nameof(Element.AccentColor)));
            Assert.That(Property.GetLocalizedName(element.IsEnabled), Is.Not.EqualTo(nameof(Element.IsEnabled)));
            Assert.That(
                Property.GetLocalizedName(element.MatteSourceKind),
                Is.Not.EqualTo(nameof(Element.MatteSourceKind))
            );
            Assert.That(Property.GetLocalizedName(element.MatteMode), Is.Not.EqualTo(nameof(Element.MatteMode)));
            Assert.That(
                Property.GetLocalizedName(element.IsVisibleInOutput),
                Is.Not.EqualTo(nameof(Element.IsVisibleInOutput))
            );
            Assert.That(Property.GetLocalizedName(element.IsLocked), Is.Not.EqualTo(nameof(Element.IsLocked)));
            Assert.That(
                Property.GetLocalizedName(animation.UseGlobalClock),
                Is.Not.EqualTo(nameof(KeyFrameAnimation<float>.UseGlobalClock))
            );
        });
    }

    [Test]
    public void An_element_only_on_the_new_side_is_added()
    {
        (Element element, _) = CreateElement();

        ProjectChangeSet changes = Detect(
            new Dictionary<string, byte[]?>(),
            new Dictionary<string, byte[]?> { [ElementPath] = ToBytes(element) },
            MainScene
        );

        ElementChanges added = changes.Scenes.Single().Elements.Single();
        Assert.Multiple(() =>
        {
            Assert.That(changes.Scenes[0].ScenePath, Is.EqualTo(MainScene.ScenePath));
            Assert.That(added.Status, Is.EqualTo(ElementChangeStatus.Added));
            Assert.That(added.ElementId, Is.EqualTo(element.Id.Value));
            Assert.That(added.ElementPath, Is.EqualTo(ElementPath));
            Assert.That(added.Name, Is.EqualTo("Clip"));
            Assert.That(added.Layer, Is.EqualTo(1));
            Assert.That(added.Start, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(added.Length, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(added.AccentColor, Is.EqualTo(Colors.Teal));
            Assert.That(added.Items.Select(item => item.Kind), Is.EqualTo(new[] { ProjectChangeKind.ElementAdded }));
        });
    }

    [Test]
    public void An_element_only_on_the_old_side_is_removed()
    {
        (Element element, _) = CreateElement();
        element.ZIndex.Value = 4;

        // A path mapped to null does not exist on that side.
        ProjectChangeSet changes = Detect(
            new Dictionary<string, byte[]?> { [ElementPath] = ToBytes(element) },
            new Dictionary<string, byte[]?> { [ElementPath] = null },
            MainScene
        );

        ElementChanges removed = changes.Scenes.Single().Elements.Single();
        Assert.Multiple(() =>
        {
            Assert.That(removed.Status, Is.EqualTo(ElementChangeStatus.Removed));
            Assert.That(removed.ElementPath, Is.EqualTo(ElementPath));
            Assert.That(removed.Layer, Is.EqualTo(4));
            Assert.That(
                removed.Items.Select(item => item.Kind),
                Is.EqualTo(new[] { ProjectChangeKind.ElementRemoved })
            );
        });
    }

    [Test]
    public void A_renamed_file_pairs_with_its_former_name_by_the_element_id()
    {
        (Element element, _) = CreateElement();
        byte[] before = ToBytes(element);

        ProjectChangeSet unchanged = Detect(
            new Dictionary<string, byte[]?> { ["scene/old.belm"] = before },
            new Dictionary<string, byte[]?> { ["scene/new.belm"] = before },
            MainScene
        );
        element.Name.Value = "Renamed";
        ProjectChangeSet changed = Detect(
            new Dictionary<string, byte[]?> { ["scene/old.belm"] = before },
            new Dictionary<string, byte[]?> { ["scene/new.belm"] = ToBytes(element) },
            MainScene
        );

        Assert.That(unchanged.IsEmpty, Is.True);
        ElementChanges modified = changed.Scenes.Single().Elements.Single();
        Assert.Multiple(() =>
        {
            Assert.That(modified.Status, Is.EqualTo(ElementChangeStatus.Modified));
            Assert.That(modified.ElementPath, Is.EqualTo("scene/new.belm"));
            Assert.That(modified.Name, Is.EqualTo("Renamed"));
            Assert.That(modified.Items.Select(item => item.PropertyName), Is.EqualTo(new[] { "Name" }));
        });
    }

    [Test]
    public void An_element_without_a_name_is_named_after_its_first_object()
    {
        (Element element, _) = CreateElement();
        element.Name.Value = string.Empty;

        ProjectChangeSet changes = Detect(
            new Dictionary<string, byte[]?>(),
            new Dictionary<string, byte[]?> { [ElementPath] = ToBytes(element) },
            MainScene
        );

        Assert.That(
            changes.Scenes.Single().Elements.Single().Name,
            Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(RectShape)))
        );
    }

    [Test]
    public void Adding_or_removing_a_transition_changes_its_slot()
    {
        (Element element, _) = CreateElement();
        byte[] without = ToBytes(element);
        element.EnterTransition.Value = new FadeTransition();
        byte[] with = ToBytes(element);

        IReadOnlyList<ProjectChange> added = DetectItems(without, with);
        IReadOnlyList<ProjectChange> removed = DetectItems(with, without);

        string fade = TypeDisplayHelpers.GetLocalizedName(typeof(FadeTransition));
        Assert.That(added, Has.Count.EqualTo(1));
        Assert.That(removed, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(added[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(added[0].PropertyName, Is.EqualTo("EnterTransition"));
            Assert.That(added[0].ObjectPath, Is.Empty);
            Assert.That(added[0].OldValue?.Text, Is.EqualTo(Strings.VersionChange_None));
            Assert.That(added[0].NewValue?.Text, Is.EqualTo(fade));
            Assert.That(removed[0].PropertyName, Is.EqualTo("EnterTransition"));
            Assert.That(removed[0].OldValue?.Text, Is.EqualTo(fade));
            Assert.That(removed[0].NewValue?.Text, Is.EqualTo(Strings.VersionChange_None));
        });
    }

    // A transition is not a time anchor: its Duration is its own, not a copy of the element's.
    [Test]
    public void Changing_a_transition_duration_is_a_property_change()
    {
        (Element element, _) = CreateElement();
        var transition = new FadeTransition();
        element.ExitTransition.Value = transition;
        byte[] before = ToBytes(element);
        transition.Duration.Value = MediaTime.FromSeconds(1);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { transition.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Duration"));
            Assert.That(items[0].NewValue?.Time, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [Test]
    public void Titles_and_paths_read_in_english()
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            (Element element, RectShape shape) = CreateElement();
            shape.Name.Value = "Box";
            byte[] before = ToBytes(element);
            element.Start.Value = MediaTime.FromSeconds(3);
            element.Length.Value = MediaTime.FromSeconds(1);
            element.ZIndex.Value = 2;
            ((SolidColorBrush)shape.Fill.Value!).Color.Value = Colors.Red;

            IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

            // Member names are cached for the process in the language they were first read in, so they are read the
            // way the detector reads them.
            string fill = PersistedMembers.DisplayName(typeof(RectShape), "Fill");
            string color = PersistedMembers.DisplayName(typeof(SolidColorBrush), "Color");
            ProjectChange colorChange = items.Single(item => item.PropertyName == "Color");
            Assert.Multiple(() =>
            {
                Assert.That(
                    items.Take(3).Select(item => item.Title),
                    Is.EqualTo(new[] { "Moved", "Trimmed the end", "Moved to another layer" })
                );
                Assert.That(colorChange.Title, Is.EqualTo($"Changed {color}"));
                Assert.That(colorChange.Path, Is.EqualTo($"Box › {fill} › {color}"));
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
