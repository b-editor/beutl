using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;

namespace Beutl.UnitTests.Api.SettingsSync;

// The rules of the "settings" document (#5086), on the document alone.
[TestFixture]
public sealed class SettingsSyncRulesTests
{
    private const string Here = "environment-here";
    private const string Other = "environment-other";
    private const string Shared = "Editor.SeekOnTimelineClick";
    private const string PerEnvironment = "Editor.FrameCacheMaxSize";

    private GlobalConfiguration _configuration = null!;
    private SettingsSyncSettingsDocument _document = null!;
    private long _sequence;

    [SetUp]
    public void SetUp()
    {
        _configuration = new GlobalConfiguration();
        _document = new SettingsSyncSettingsDocument(_configuration);
        _sequence = 0;
    }

    [TearDown]
    public void TearDown() => _document.Dispose();

    [Test]
    public void The_outbox_wins_over_the_cloud()
    {
        JsonObject cloud = Document((Shared, Slots(@default: true, own: (Here, true))));

        JsonObject merged = _document.Merge(
            cloud,
            Local((Shared, true)),
            [Entry(Shared, SettingsSyncSlot.Default, false), Entry(Shared, SettingsSyncSlot.Environment, false)],
            new SettingsSyncMergeContext(Here)
        );

        Assert.Multiple(() =>
        {
            Assert.That(Slot(merged, Shared, "default"), Is.EqualTo(false));
            Assert.That(OwnValue(merged, Shared, Here), Is.EqualTo(false));
        });
    }

    [Test]
    public void An_environment_uses_its_own_value_then_the_default()
    {
        JsonObject cloud = Document(
            (Shared, Slots(@default: false, own: (Other, true))),
            ("Editor.ClampResizeToOriginalLength", Slots(@default: true, own: (Here, false)))
        );

        _document.Apply(cloud, new SettingsSyncMergeContext(Here), new HashSet<string>());

        Assert.Multiple(() =>
        {
            // No own value here: the default.
            Assert.That(_configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            // An own value here wins over the default.
            Assert.That(_configuration.EditorConfig.ClampResizeToOriginalLength.Value, Is.False);
        });
    }

    [Test]
    public void A_Shared_edit_goes_to_the_value_this_environment_uses()
    {
        var change = new SettingsSyncLocalChange(Shared, false);

        Assert.Multiple(() =>
        {
            Assert.That(
                Slots(change, SettingsSyncEditScope.Auto, splitKeys: []),
                Is.EqualTo(new[] { SettingsSyncSlot.Default })
            );
            Assert.That(
                Slots(change, SettingsSyncEditScope.Auto, splitKeys: [Shared]),
                Is.EqualTo(new[] { SettingsSyncSlot.Environment })
            );
            Assert.That(
                Slots(change, SettingsSyncEditScope.ThisEnvironment, splitKeys: []),
                Is.EqualTo(new[] { SettingsSyncSlot.Environment })
            );

            // All environments: the default, and this environment's own value goes, so the edit applies here too.
            SettingsSyncWrite[] all =
            [
                .. _document.ToWrites(change, SettingsSyncEditScope.AllEnvironments, new HashSet<string> { Shared }),
            ];
            Assert.That(
                all.Select(write => (write.Slot, write.Removed)),
                Is.EqualTo(new[] { (SettingsSyncSlot.Default, false), (SettingsSyncSlot.Environment, true) })
            );
        });
    }

    [Test]
    public void A_PerEnvironment_edit_goes_to_this_environments_own_value_only()
    {
        var change = new SettingsSyncLocalChange(PerEnvironment, 1024);

        foreach (SettingsSyncEditScope scope in Enum.GetValues<SettingsSyncEditScope>())
        {
            Assert.That(
                Slots(change, scope, splitKeys: []),
                Is.EqualTo(new[] { SettingsSyncSlot.Environment }),
                scope.ToString()
            );
        }
    }

    [Test]
    public void PerEnvironment_values_are_never_written_by_another_environment()
    {
        JsonObject cloud = Document((PerEnvironment, Slots(own: (Here, 512))));

        // Whatever the other environment's outbox holds, it reaches only its own value.
        JsonObject merged = _document.Merge(
            cloud,
            Local((PerEnvironment, 2048)),
            [
                Entry(PerEnvironment, SettingsSyncSlot.Default, 1),
                Entry(PerEnvironment, SettingsSyncSlot.Every, 2),
                Entry(PerEnvironment, SettingsSyncSlot.Environment, 3),
            ],
            new SettingsSyncMergeContext(Other)
        );

        Assert.Multiple(() =>
        {
            Assert.That(OwnValue(merged, PerEnvironment, Here), Is.EqualTo(512));
            Assert.That(OwnValue(merged, PerEnvironment, Other), Is.EqualTo(3));
            Assert.That(HasSlot(merged, PerEnvironment, "default"), Is.False);
        });
    }

    [Test]
    public void Keys_this_build_does_not_know_are_kept()
    {
        JsonObject cloud = Document(
            ("View.SettingOfANewerBuild", Slots(@default: "kept", own: (Other, "kept too"))),
            ("Editor.TimelineLayerSize", JsonValue.Create("a form this build cannot read")),
            (Shared, new JsonObject { ["default"] = true, ["locked"] = true })
        );
        cloud["documentOfANewerBuild"] = new JsonObject { ["x"] = 1 };

        JsonObject merged = _document.Merge(
            cloud,
            _document.CaptureLocal(),
            [Entry(Shared, SettingsSyncSlot.Default, false)],
            new SettingsSyncMergeContext(Here)
        );

        JsonObject values = merged["values"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(
                JsonNode.DeepEquals(values["View.SettingOfANewerBuild"], cloud["values"]!["View.SettingOfANewerBuild"])
            );
            Assert.That(
                values["Editor.TimelineLayerSize"]!.GetValue<string>(),
                Is.EqualTo("a form this build cannot read")
            );
            Assert.That(values[Shared]!["locked"]!.GetValue<bool>(), Is.True);
            Assert.That(values[Shared]!["default"]!.GetValue<bool>(), Is.False);
            Assert.That(merged["documentOfANewerBuild"]!["x"]!.GetValue<int>(), Is.EqualTo(1));
            // Settings that never leave the machine are never read into the document.
            Assert.That(values.ContainsKey("View.RecentFiles"), Is.False);
            Assert.That(values.ContainsKey("AiAgent.LiveMcpToken"), Is.False);
        });
    }

    [Test]
    public void A_key_missing_from_the_cloud_is_filled_from_here_and_never_reset_to_a_default()
    {
        JsonObject cloud = Document(("Editor.ClampResizeToOriginalLength", Slots(own: (Other, false))));

        JsonObject merged = _document.Merge(
            cloud,
            Local((Shared, false), ("Editor.ClampResizeToOriginalLength", true), (PerEnvironment, 300)),
            [],
            new SettingsSyncMergeContext(Here)
        );

        Assert.Multiple(() =>
        {
            Assert.That(Slot(merged, Shared, "default"), Is.EqualTo(false));
            // It has no default, so this environment's value becomes it; the other environment keeps its own.
            Assert.That(Slot(merged, "Editor.ClampResizeToOriginalLength", "default"), Is.EqualTo(true));
            Assert.That(OwnValue(merged, "Editor.ClampResizeToOriginalLength", Other), Is.EqualTo(false));
            // An environment's first sync uploads its PerEnvironment values as its own.
            Assert.That(OwnValue(merged, PerEnvironment, Here), Is.EqualTo(300));
        });
    }

    [Test]
    public void Every_environment_takes_the_default_and_loses_its_own_value()
    {
        JsonObject cloud = Document((Shared, Slots(@default: true, own: (Other, true))));

        JsonObject merged = _document.Merge(
            cloud,
            Local((Shared, true)),
            [Entry(Shared, SettingsSyncSlot.Every, false)],
            new SettingsSyncMergeContext(Here)
        );

        Assert.Multiple(() =>
        {
            Assert.That(Slot(merged, Shared, "default"), Is.EqualTo(false));
            Assert.That(HasSlot(merged, Shared, "environments"), Is.False);
        });
    }

    [Test]
    public void Turning_sync_on_never_touches_another_environments_own_values()
    {
        JsonObject cloud = Document(
            (Shared, Slots(@default: true, own: (Other, true))),
            (PerEnvironment, Slots(own: (Other, 64)))
        );
        JsonObject local = Local((Shared, false), (PerEnvironment, 128));

        JsonObject useCloud = _document.Merge(
            cloud,
            local,
            [],
            new SettingsSyncMergeContext(Here, SettingsSyncEnableChoice.UseCloud)
        );
        JsonObject replaceCloud = _document.Merge(
            cloud,
            local,
            [],
            new SettingsSyncMergeContext(Here, SettingsSyncEnableChoice.ReplaceCloud)
        );

        Assert.Multiple(() =>
        {
            Assert.That(Slot(useCloud, Shared, "default"), Is.EqualTo(true));
            Assert.That(Slot(replaceCloud, Shared, "default"), Is.EqualTo(false));
            foreach (JsonObject merged in new[] { useCloud, replaceCloud })
            {
                Assert.That(OwnValue(merged, Shared, Other), Is.EqualTo(true));
                Assert.That(OwnValue(merged, PerEnvironment, Other), Is.EqualTo(64));
                Assert.That(OwnValue(merged, PerEnvironment, Here), Is.EqualTo(128));
            }
        });
    }

    [Test]
    public void An_apply_reads_the_whole_section_so_Theme_and_the_window_bounds_stay()
    {
        ViewConfig view = _configuration.ViewConfig;
        view.Theme.Value = BuiltinThemeIds.Light;
        view.WindowSize.Value = (800, 600);
        view.WindowPosition.Value = (10, 20);

        SettingsSyncApplyResult result = _document.ApplyValues(
            new Dictionary<string, JsonNode?> { ["View.UseCustomAccentColor"] = true }
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.AppliedKeys, Is.EqualTo(new[] { "View.UseCustomAccentColor" }));
            Assert.That(view.UseCustomAccentColor.Value, Is.True);
            Assert.That(view.Theme.Value, Is.EqualTo(BuiltinThemeIds.Light));
            Assert.That(view.WindowSize.Value, Is.EqualTo((800, 600)));
            Assert.That(view.WindowPosition.Value, Is.EqualTo((10, 20)));
        });
    }

    [Test]
    public void An_apply_is_not_recorded()
    {
        int recorded = 0;
        _document.LocalChanged += (_, _) => recorded++;

        _document.ApplyValues(new Dictionary<string, JsonNode?> { [Shared] = false });
        _configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(_configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            // Only the edit after the apply.
            Assert.That(recorded, Is.EqualTo(1));
        });
    }

    private SettingsSyncSlot[] Slots(
        SettingsSyncLocalChange change,
        SettingsSyncEditScope scope,
        HashSet<string> splitKeys
    ) => [.. _document.ToWrites(change, scope, splitKeys).Select(write => write.Slot)];

    private SettingsSyncOutboxEntry Entry(string key, SettingsSyncSlot slot, JsonNode? value) =>
        new(SettingsSyncSettingsDocument.DocumentName, key, slot, value, Removed: false, ++_sequence);

    private static JsonObject Local(params (string Key, JsonNode? Value)[] values)
    {
        var local = new JsonObject();
        foreach ((string key, JsonNode? value) in values)
            local[key] = value;
        return local;
    }

    private static JsonObject Document(params (string Key, JsonNode Slots)[] values)
    {
        var entries = new JsonObject();
        foreach ((string key, JsonNode slots) in values)
            entries[key] = slots;
        return new JsonObject { ["schema"] = 1, ["values"] = entries };
    }

    private static JsonObject Slots(JsonNode? @default = null, (string Id, JsonNode? Value)? own = null)
    {
        var slots = new JsonObject();
        if (@default is not null)
            slots["default"] = @default;
        if (own is { } value)
            slots["environments"] = new JsonObject { [value.Id] = value.Value };
        return slots;
    }

    private static object? Slot(JsonObject content, string key, string slot) => Scalar(content["values"]![key]![slot]);

    private static object? OwnValue(JsonObject content, string key, string environmentId) =>
        Scalar(content["values"]![key]!["environments"]?[environmentId]);

    private static bool HasSlot(JsonObject content, string key, string slot) =>
        content["values"]![key]!.AsObject().ContainsKey(slot);

    // A number is read from its text: a value made from an int does not read as a double.
    private static object? Scalar(JsonNode? node) =>
        node?.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            System.Text.Json.JsonValueKind.Number => double.Parse(
                node.ToJsonString(),
                System.Globalization.CultureInfo.InvariantCulture
            )
                is var number
            && number == Math.Floor(number)
                ? (object)(int)number
                : number,
            System.Text.Json.JsonValueKind.String => node.GetValue<string>(),
            _ => node?.ToJsonString(),
        };
}
