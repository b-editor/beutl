using System.Reactive.Disposables;
using Beutl.Editor.Components.Helpers;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor;

// The settings pages, the preview settings tab and the player bind their editors to the settings through
// SettingBinding, so a setting behaves the same whichever view it is opened from.
[TestFixture]
public sealed class SettingBindingTests
{
    [Test]
    public void Opening_a_view_leaves_the_setting_as_it_is()
    {
        using var disposables = new CompositeDisposable();
        IProperty<int> timeout = Property.CreateValue(0);
        IProperty<string?> path = Property.CreateValue<string?>("  /opt/git  ");
        int writes = 0;

        ReactiveProperty<int> timeoutEditor = SettingBinding.Bind(timeout, v => v, v => Math.Max(1, v), disposables);
        ReactiveProperty<string> pathEditor = SettingBinding.Bind(
            path,
            v => v ?? string.Empty,
            v => string.IsNullOrWhiteSpace(v) ? null : v.Trim(),
            disposables
        );
        ReactiveProperty<int> indexEditor = SettingBinding.Bind(timeout.GetObservable(), _ => writes++, disposables);

        Assert.Multiple(() =>
        {
            Assert.That(timeout.Value, Is.Zero, "Showing the value does not clamp it.");
            Assert.That(path.Value, Is.EqualTo("  /opt/git  "), "Showing the value does not trim it.");
            Assert.That(writes, Is.Zero);
            Assert.That(timeoutEditor.Value, Is.Zero);
            Assert.That(pathEditor.Value, Is.EqualTo("  /opt/git  "));
            Assert.That(indexEditor.Value, Is.Zero);
        });
    }

    [Test]
    public void An_edit_writes_the_setting_through_its_conversion()
    {
        using var disposables = new CompositeDisposable();
        IProperty<float> exposure = Property.CreateValue(1f);
        ReactiveProperty<double> editor = SettingBinding.Bind(exposure, v => (double)v, v => (float)v, disposables);

        editor.Value = 1.5;

        Assert.That(exposure.Value, Is.EqualTo(1.5f));
    }

    [Test]
    public void A_change_to_the_setting_reaches_the_editor()
    {
        using var disposables = new CompositeDisposable();
        IProperty<bool> setting = Property.CreateValue(false);
        ReactiveProperty<bool> editor = SettingBinding.Bind(setting, disposables);

        setting.Value = true;

        Assert.That(editor.Value, Is.True);
    }

    [Test]
    public void A_setting_of_a_reference_type_reads_and_writes()
    {
        using var disposables = new CompositeDisposable();
        IProperty<string?> path = Property.CreateValue<string?>(null);
        ReactiveProperty<string> editor = SettingBinding.Bind(
            path,
            v => v ?? string.Empty,
            v => string.IsNullOrWhiteSpace(v) ? null : v.Trim(),
            disposables
        );
        Assert.That(editor.Value, Is.Empty);

        editor.Value = " /opt/custom/git ";
        Assert.That(path.Value, Is.EqualTo("/opt/custom/git"));
        Assert.That(editor.Value, Is.EqualTo("/opt/custom/git"), "The setting changed, so the editor shows it.");

        editor.Value = "  ";
        Assert.Multiple(() =>
        {
            Assert.That(path.Value, Is.Null);
            Assert.That(editor.Value, Is.Empty);
        });
    }

    // At the clamp, an edit past it leaves the setting as it was and raises no change.
    [Test]
    public void An_edit_the_setting_turns_down_shows_what_the_setting_holds()
    {
        using var disposables = new CompositeDisposable();
        IProperty<int> threshold = Property.CreateValue(1);
        ReactiveProperty<int> editor = SettingBinding.Bind(
            threshold,
            v => v,
            v => Math.Max(1, v),
            disposables,
            showHeld: true
        );

        editor.Value = 0;

        Assert.Multiple(() =>
        {
            Assert.That(threshold.Value, Is.EqualTo(1));
            Assert.That(editor.Value, Is.EqualTo(1));
        });
    }

    // A path is typed a letter at a time, so a space at its end waits for the next one rather than being trimmed away.
    [Test]
    public void Text_being_typed_keeps_its_last_space()
    {
        using var disposables = new CompositeDisposable();
        IProperty<string?> path = Property.CreateValue<string?>("/Program");
        ReactiveProperty<string> editor = SettingBinding.Bind(
            path,
            v => v ?? string.Empty,
            v => string.IsNullOrWhiteSpace(v) ? null : v.Trim(),
            disposables
        );

        editor.Value = "/Program ";
        Assert.That(editor.Value, Is.EqualTo("/Program "));

        editor.Value = "/Program F";
        Assert.That(path.Value, Is.EqualTo("/Program F"));
    }

    [Test]
    public void A_view_written_through_a_method_writes_only_on_an_edit()
    {
        using var disposables = new CompositeDisposable();
        IProperty<int> setting = Property.CreateValue(2);
        var written = new List<int>();
        ReactiveProperty<int> editor = SettingBinding.Bind(setting.GetObservable(), written.Add, disposables);

        editor.Value = 3;

        Assert.That(written, Is.EqualTo(new[] { 3 }));
    }
}
