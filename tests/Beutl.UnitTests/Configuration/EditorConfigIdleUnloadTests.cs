using Beutl.Configuration;
using NUnit.Framework;

namespace Beutl.UnitTests.Configuration;

// The settings of the idle unload of background projects (#4791).
[TestFixture]
public class EditorConfigIdleUnloadTests() : GlobalConfigurationFileFixture("editor-config-idle-unload-")
{
    [Test]
    public void Idle_unload_is_on_with_ten_minutes_by_default()
    {
        var config = new EditorConfig();

        Assert.Multiple(() =>
        {
            Assert.That(config.AutoUnloadIdleProject.Value, Is.True);
            Assert.That(config.IdleUnloadTimeoutMinutes.Value, Is.EqualTo(10));
        });
    }

    [Test]
    public void A_file_saved_before_the_settings_existed_restores_the_defaults()
    {
        GlobalConfiguration config = Restore("""{"Editor":{"SeekOnTimelineClick":false}}""");

        Assert.Multiple(() =>
        {
            Assert.That(config.RestoreFailures, Is.Empty);
            Assert.That(config.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(config.EditorConfig.AutoUnloadIdleProject.Value, Is.True);
            Assert.That(config.EditorConfig.IdleUnloadTimeoutMinutes.Value, Is.EqualTo(10));
        });
    }

    [Test]
    public void Changes_are_saved_as_they_are_made_and_restored()
    {
        GlobalConfiguration config = Restore("{}");
        config.EditorConfig.AutoUnloadIdleProject.Value = false;
        config.EditorConfig.IdleUnloadTimeoutMinutes.Value = 25;

        // No explicit save: changing a setting writes the file.
        GlobalConfiguration reopened = CreateConfiguration();
        reopened.Restore(SettingsPath);

        Assert.Multiple(() =>
        {
            Assert.That(reopened.EditorConfig.AutoUnloadIdleProject.Value, Is.False);
            Assert.That(reopened.EditorConfig.IdleUnloadTimeoutMinutes.Value, Is.EqualTo(25));
        });
    }
}
