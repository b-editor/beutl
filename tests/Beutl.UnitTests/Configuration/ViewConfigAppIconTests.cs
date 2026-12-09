using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Serialization;

using NUnit.Framework;

namespace Beutl.UnitTests.Configuration;

[TestFixture]
public class ViewConfigAppIconTests
{
    [Test]
    public void The_app_icon_starts_dark()
    {
        Assert.That(new ViewConfig().AppIcon.Value, Is.EqualTo(AppIconMode.Dark));
    }

    [TestCase(AppIconMode.Light)]
    [TestCase(AppIconMode.FollowTheme)]
    public void A_chosen_app_icon_is_kept_after_a_round_trip(AppIconMode mode)
    {
        var source = new ViewConfig();
        source.AppIcon.Value = mode;

        JsonObject json = CoreSerializer.SerializeToJsonObject(source);
        var restored = new ViewConfig();
        CoreSerializer.PopulateFromJsonObject(restored, json);

        Assert.That(restored.AppIcon.Value, Is.EqualTo(mode));
    }

    // ViewConfig reports only the settings it lists as changed, and only a reported change is saved.
    [Test]
    public void Choosing_an_app_icon_reports_a_change()
    {
        var config = new ViewConfig();
        int changes = 0;
        config.ConfigurationChanged += (_, _) => changes++;

        config.AppIcon.Value = AppIconMode.Light;

        Assert.That(changes, Is.EqualTo(1));
    }
}
